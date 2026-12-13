using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using XcpCam.Application;
using XcpCam.Core;

namespace XcpCam;

public sealed partial class MainWindow
{
    private bool _renderOpen, _renderStress, _renderBind = true;
    private int _renderStart, _renderEnd, _renderFps = 60;
    private int _renderSubsteps = 2;
    private bool _physicsFixLoaded, _customPhysics;
    private float _physicsFps = 60;
    internal Func<bool>? IsPhysicsFixLoaded;

    private void OpenRenderSettings()
    {
        if(_comp == null) return;
        _physicsFixLoaded = IsPhysicsFixLoaded?.Invoke() == true;
        _renderStart = _comp.FirstFrame;
        _renderEnd = _comp.LastFrame > _renderStart ? _comp.LastFrame : _tl.Length;
        _renderOpen = true;
    }

    internal static bool RenderCancelPressed() => Win32.GameIsForeground() &&
        (Win32.GetAsyncKeyState(0x11) & 0x8000) != 0 && (Win32.GetAsyncKeyState(0x7B) & 0x8000) != 0;

    private static void PositionRenderWindow(float width)
    {
        var viewport = ImGui.GetMainViewport();
        width = MathF.Min(width * XcpStyle.Scale, viewport.WorkSize.X * 0.96f);
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), new Vector2(width, viewport.WorkSize.Y * 0.94f));
    }

    internal void DrawRenderSettings()
    {
        if(!_renderOpen) return;
        if(!IsOpen || !_clientState.IsGPosing || _comp == null) { _renderOpen = false; return; }

        bool brio = _config.UseBrioTheme;
        using var style = XcpStyle.PushWindow(brio);
        PositionRenderWindow(500f);
        if(ImGui.Begin($"{I18n.T("render.title")}###xcpcam_render", ref _renderOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            using(UiWidgets.Card("render_output", brio))
            {
                UiWidgets.SectionHeader(I18n.T("render.output"), brio, FontAwesomeIcon.Video, I18n.T("render.note"));
                ImGui.TextDisabled(I18n.T("render.format_note"));
                RenderFieldLabel("render.start");
                ImGui.SetNextItemWidth(UiWidgets.InnerAvailWidth);
                ImGui.InputInt("##render_start", ref _renderStart);
                RenderFieldLabel("render.end");
                ImGui.SetNextItemWidth(UiWidgets.InnerAvailWidth);
                ImGui.InputInt("##render_end", ref _renderEnd);
                RenderFieldLabel("render.fps");
                ImGui.SetNextItemWidth(UiWidgets.InnerAvailWidth);
                ImGui.InputInt("##render_fps", ref _renderFps);
            }

            ImGui.Spacing();
            using(UiWidgets.Card("render_simulation", brio))
            {
                UiWidgets.SectionHeader(I18n.T("render.simulation"), brio, FontAwesomeIcon.SlidersH);
                RenderFieldLabel("render.substeps", I18n.T("render.substeps_tip"));
                int index = _renderSubsteps switch { 1 => 0, 4 => 2, _ => 1 };
                if(UiWidgets.Segmented("render_substeps", ref index, ["1×", "2×", "4×"], brio,
                    UiWidgets.InnerAvailWidth - 2f * XcpStyle.Scale))
                    _renderSubsteps = 1 << index;

                ImGui.Checkbox(I18n.T("render.custom_physics"), ref _customPhysics);
                ImGui.SameLine();
                UiWidgets.HelpMarker(I18n.T("render.physics_tip"));
                if(_customPhysics)
                {
                    RenderFieldLabel("render.physics_fps");
                    ImGui.SetNextItemWidth(UiWidgets.InnerAvailWidth);
                    ImGui.InputFloat("##render_physics_fps", ref _physicsFps, 0.5f, 5f, "%.1f");
                }
                if(_physicsFixLoaded) UiWidgets.StatusDot(XcpStyle.Info, I18n.T("render.physics_fix"));
            }

            ImGui.Spacing();
            using(UiWidgets.Card("render_sync", brio))
            {
                UiWidgets.SectionHeader(I18n.T("render.sync"), brio, FontAwesomeIcon.Link);
                ImGui.Checkbox(I18n.T("render.bind", Playback.SourceName), ref _renderBind);
                ImGui.Checkbox(I18n.T("render.stress"), ref _renderStress);
            }

            ImGui.Spacing();
            DrawRenderActions(brio);
        }
        ImGui.End();
    }

    private static void RenderFieldLabel(string key, string? tip = null)
    {
        float s = XcpStyle.Scale;
        float fieldX = ImGui.GetCursorPosX() + UiWidgets.InnerAvailWidth - 210f * s;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(I18n.T(key));
        if(tip != null)
        {
            ImGui.SameLine();
            UiWidgets.HelpMarker(tip);
        }
        // Keep the field on its own line if the translated label needs the space.
        if(ImGui.GetItemRectMax().X + 8f * s <= ImGui.GetWindowPos().X + fieldX)
            ImGui.SameLine(fieldX);
    }

    private void DrawRenderActions(bool brio)
    {
        RenderSchedule? plan = null;
        ImGui.PushTextWrapPos(0);
        if(_renderStart < 0 || _renderEnd <= _renderStart || _renderEnd > _tl.Length || _renderFps is < 1 or > 240)
            UiWidgets.StatusDot(XcpStyle.Warning, I18n.T("render.invalid", _tl.Length));
        else if(_customPhysics && (!float.IsFinite(_physicsFps) || _physicsFps is < 1 or > 240))
            UiWidgets.StatusDot(XcpStyle.Warning, I18n.T("render.physics_invalid"));
        else if(!_brio.CurrentCameraIsFree || _sync.Bound || _session.Recorder.IsRecording || _importWork != null)
            UiWidgets.StatusDot(XcpStyle.Warning, I18n.T("render.require"));
        else
        {
            int physics = _customPhysics ? (int)MathF.Round(_physicsFps * 10, MidpointRounding.AwayFromZero) : 0;
            plan = new RenderSchedule(_renderStart, _renderEnd, _tl.Fps, _renderFps, _renderSubsteps, physics);
            UiWidgets.StatusDot(XcpStyle.Success, I18n.T("render.summary", plan.Count, (double)plan.Count / plan.Fps, plan.Rate, plan.StepsPerFrame));
            if(_customPhysics) ImGui.TextDisabled(I18n.T("render.physics_target", physics / 10.0));
        }
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        ImGui.BeginDisabled(plan == null);
        if(UiWidgets.IconTextButton("render_save", FontAwesomeIcon.FolderOpen, I18n.T("render.save"),
            active: plan != null, brioTheme: brio) && plan != null)
            OpenRenderSaveDialog(plan);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if(UiWidgets.IconTextButton("render_close", FontAwesomeIcon.Times, I18n.T("common.close"), brioTheme: brio))
            _renderOpen = false;
    }

    private void OpenRenderSaveDialog(RenderSchedule plan)
    {
        uint viewport = ImGui.GetMainViewport().ID;
        bool bind = _renderBind, stress = _renderStress;
        string suffix = plan.PhysicsTenths > 0 ? FormattableString.Invariant($"-phys{plan.PhysicsTenths / 10.0:0.#}") : "";
        _renderOpen = false;
        FileDialog.SaveFileDialog($"{I18n.T("render.title")}###xcpcam_video", "MP4{.mp4}", $"XcpCam-{DateTime.Now:yyyyMMdd-HHmmss}-{plan.SubstepMultiplier}x{suffix}", ".mp4",
            (ok, path) =>
            {
                if(!ok) { _renderOpen = true; return; }
                if(!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) path += ".mp4";
                _lastDir = Path.GetDirectoryName(path) ?? _lastDir;
                _session.Render.Queue(new RenderRequest(plan, path, viewport, bind, stress));
            }, _lastDir, true);
    }

    internal void DrawRenderProgress()
    {
        var render = _session.Render;
        bool brio = _config.UseBrioTheme;
        using var style = XcpStyle.PushWindow(brio);
        PositionRenderWindow(380f);
        if(ImGui.Begin($"{I18n.T("render.title")}###xcpcam_progress", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse))
        {
            using(UiWidgets.Card("render_progress", brio))
            {
                string phase = render.PreRolling ? "render.preroll" : render.Written == render.Total ? "render.finalizing" : "render.running";
                UiWidgets.SectionHeader(I18n.T(phase), brio, FontAwesomeIcon.Video);
                float fraction = (float)render.Written / Math.Max(1, render.Total);
                ImGui.PushStyleColor(ImGuiCol.PlotHistogram, XcpStyle.ActiveAccent(brio));
                ImGui.ProgressBar(fraction, new Vector2(UiWidgets.InnerAvailWidth, 0), "");
                ImGui.PopStyleColor();
                UiWidgets.StatusDot(XcpStyle.Info, I18n.T("render.progress", render.Written, render.Total, render.Elapsed));
            }
            ImGui.Spacing();
            if(UiWidgets.IconTextButton("render_cancel", FontAwesomeIcon.Stop, I18n.T("common.cancel"), brioTheme: brio))
                render.Cancel();
            ImGui.SameLine();
            ImGui.TextDisabled("Ctrl+F12");
        }
        ImGui.End();
    }
}
