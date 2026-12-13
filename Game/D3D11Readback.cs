using System;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using XcpCam.Core;
using XcpCam.Rendering;

namespace XcpCam;

/// <summary>One staging texture, one completion event and one packed CPU image per render.
/// Only the draw callback touches the immediate context. Present submits the queued copy.</summary>
internal sealed unsafe class D3D11Readback : IDisposable
{
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<ID3D11Texture2D> _staging;
    private ComPtr<ID3D11Query> _complete;
    private VideoFrame? _image;
    private DXGI_FORMAT _format;
    private bool _disposed;
    public bool Pending { get; private set; }
    public int Format => (int)_format;
    private volatile string _stage = "init";
    public string Stage { get => _stage; private set => _stage = value; }

    private void Check(int hr)
    {
        if(hr >= 0) return;
        int reason = _device.Get() == null ? 0 : _device.Get()->GetDeviceRemovedReason();
        throw new COMException($"D3D11 {Stage} 0x{hr:X8} (device 0x{reason:X8})", hr);
    }

    private void Allocate(ID3D11Device* device, D3D11_TEXTURE2D_DESC desc)
    {
        Stage = "allocate";
        VideoFrame.RequireFormat((int)desc.Format);
        int width = checked((int)desc.Width), height = checked((int)desc.Height);
        if(width < 2 || height < 2 || (width & 1) != 0 || (height & 1) != 0)
            throw new InvalidOperationException(I18n.T("render.format"));
        int pitch = checked(width * 4);
        var image = new VideoFrame(width, height, pitch, GC.AllocateUninitializedArray<byte>(checked(pitch * height)));
        desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        desc.BindFlags = desc.MiscFlags = 0;
        var query = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_EVENT };
        using var staging = default(ComPtr<ID3D11Texture2D>);
        using var complete = default(ComPtr<ID3D11Query>);
        using var context = default(ComPtr<ID3D11DeviceContext>);
        Check(device->CreateTexture2D(&desc, null, staging.GetAddressOf()));
        Check(device->CreateQuery(&query, complete.GetAddressOf()));
        device->GetImmediateContext(context.GetAddressOf());
        if(context.Get() == null) throw new InvalidOperationException(I18n.T("render.gpu_unavailable"));
        _device = new ComPtr<ID3D11Device>(device);
        context.Swap(ref _context);
        staging.Swap(ref _staging);
        complete.Swap(ref _complete);
        _image = image;
        _format = desc.Format;
    }

    public void Submit(ID3D11Texture2D* source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if(Pending) throw new InvalidOperationException(I18n.T("render.order"));
        Stage = "source";
        if(source == null) throw new InvalidOperationException(I18n.T("render.gpu_unavailable"));
        D3D11_TEXTURE2D_DESC desc;
        source->GetDesc(&desc);
        if(desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || desc.MipLevels != 1)
            throw new InvalidOperationException(I18n.T("render.format"));
        using var device = default(ComPtr<ID3D11Device>);
        source->GetDevice(device.GetAddressOf());
        if(device.Get() == null) throw new InvalidOperationException(I18n.T("render.gpu_unavailable"));
        if(_image == null) Allocate(device.Get(), desc);
        if(device.Get() != _device.Get() || desc.Format != _format || desc.Width != _image!.Width || desc.Height != _image.Height)
            throw new InvalidOperationException(I18n.T("render.format"));
        Stage = "copy";
        _context.Get()->CopyResource((ID3D11Resource*)_staging.Get(), (ID3D11Resource*)source);
        _context.Get()->End((ID3D11Asynchronous*)_complete.Get());
        Pending = true;
        Stage = "gpu-pending";
    }

    /// <summary>Poll once. The caller must finish using the returned buffer before submitting again.</summary>
    public VideoFrame? Poll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if(!Pending || _image == null) throw new InvalidOperationException(I18n.T("render.order"));
        var context = _context.Get();
        Stage = "query";
        int hr = context->GetData((ID3D11Asynchronous*)_complete.Get(), null, 0,
            (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH);
        if(hr == 1) { Stage = "gpu-pending"; return null; } // S_FALSE
        Check(hr);
        Stage = "map";
        var resource = (ID3D11Resource*)_staging.Get();
        D3D11_MAPPED_SUBRESOURCE mapped;
        hr = context->Map(resource, 0, D3D11_MAP.D3D11_MAP_READ,
            (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
        if(hr == unchecked((int)0x887A000A)) { Stage = "map-pending"; return null; } // DXGI_ERROR_WAS_STILL_DRAWING
        Check(hr);
        try
        {
            Stage = "rows";
            if(mapped.pData == null || mapped.RowPitch < _image.Pitch)
                throw new InvalidOperationException(I18n.T("render.format"));
            var src = (byte*)mapped.pData;
            for(int y = 0; y < _image.Height; y++, src += mapped.RowPitch)
                new ReadOnlySpan<byte>(src, _image.Pitch).CopyTo(_image.Pixels.AsSpan(y * _image.Pitch, _image.Pitch));
        }
        finally
        {
            Stage = "unmap";
            context->Unmap(resource, 0);
        }
        Pending = false;
        Stage = "normalize";
        _image.Normalize(Format);
        Stage = "ready";
        return _image;
    }

    public void Dispose()
    {
        if(_disposed) return;
        _disposed = true;
        Pending = false;
        Stage = "release";
        _complete.Reset();
        _staging.Reset();
        _context.Reset();
        _device.Reset();
        _image = null;
    }
}
