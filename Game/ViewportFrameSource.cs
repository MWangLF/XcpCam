using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Component.GUI;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using XcpCam.Core;
using XcpCam.Rendering;

namespace XcpCam;

internal sealed class ViewportFrameSource(IGameGui gui, IUiBuilder ui)
{
    public IDisposable HideControls() => new PoseControls(gui, ui);

    // Only the editor panels are hidden. Leave intentional stamps and photo effects in the shot.
    private sealed unsafe class PoseControls : IDisposable
    {
        private readonly IGameGui _gui;
        private readonly IUiBuilder _ui;
        private readonly bool _disableHide;
        private readonly List<(string Name, nint Address, ushort Id)> _visible = [];

        public PoseControls(IGameGui gui, IUiBuilder ui)
        {
            _gui = gui;
            _ui = ui;
            _disableHide = ui.DisableAutomaticUiHide;
            try
            {
                // We still need Draw callbacks while the user has hidden the HUD.
                ui.DisableAutomaticUiHide = true;
                foreach(string name in new[] { "CameraSetting", "GroupPoseGuide" })
                {
                    var addon = gui.GetAddonByName<AtkUnitBase>(name);
                    if(addon == null || !addon->IsVisible) continue;
                    _visible.Add((name, (nint)addon, addon->Id));
                    addon->IsVisible = false;
                }
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            _ui.DisableAutomaticUiHide = _disableHide;
            foreach(var (name, address, id) in _visible)
            {
                var addon = _gui.GetAddonByName<AtkUnitBase>(name);
                if((nint)addon == address && addon->Id == id) addon->IsVisible = true;
            }
            _visible.Clear();
        }
    }

    // Update and Draw run serially on Dalamud's main thread. No back-buffer reference crosses Present.
    internal sealed class Capture(uint viewportId) : IDisposable
    {
        private readonly D3D11Readback _reader = new();
        private VideoFrame? _ready;
        private ExceptionDispatchInfo? _error;
        private nint _swapChain;
        public bool Requested { get; private set; }
        public int Format => _reader.Format;
        public string Stage => _reader.Stage;

        public VideoFrame? RequestOrTake()
        {
            _error?.Throw();
            if(_ready == null) { Requested = true; return null; }
            var frame = _ready;
            _ready = null;
            Requested = false;
            return frame;
        }

        public unsafe void Draw()
        {
            if(!Requested || _error != null || _ready != null) return;
            try
            {
                var device = Device.Instance();
                if(device == null || device->SwapChain == null || ImGui.GetMainViewport().ID != viewportId)
                    throw new InvalidOperationException(I18n.T("render.gpu_unavailable"));
                var chain = (IDXGISwapChain*)device->SwapChain->DXGISwapChain;
                if(chain == null || (_swapChain != 0 && (nint)chain != _swapChain))
                    throw new InvalidOperationException(I18n.T("render.gpu_unavailable"));
                _swapChain = (nint)chain;
                if(_reader.Pending) { _ready = _reader.Poll(); return; }

                using var backBuffer = default(ComPtr<ID3D11Texture2D>);
                fixed(Guid* iid = &IID.IID_ID3D11Texture2D)
                {
                    int hr = chain->GetBuffer(0, iid, (void**)backBuffer.GetAddressOf());
                    if(hr < 0) throw new COMException($"DXGI GetBuffer 0x{hr:X8}", hr);
                }
                _reader.Submit(backBuffer.Get());
            }
            catch(Exception ex) { _error = ExceptionDispatchInfo.Capture(ex); }
        }

        public void Dispose()
        {
            Requested = false;
            _ready = null;
            _reader.Dispose();
        }
    }
}
