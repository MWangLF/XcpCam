using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Dalamud.Plugin.Services;
using XcpCam.BrioInterop;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed class EditorSession : IDisposable
{
    private readonly BrioBridge _brio;
    private readonly IPluginLog _log;
    private readonly BoneSource _bones;
    private readonly ITargetManager _targets;
    private bool _wasGpose;
    private float? _lookSynced;
    private SpaceBasis? _lookBasis;

    public CamTimeline Timeline { get; } = new();
    public EditorPlayback Playback { get; }
    public CameraComposition Composition { get; }
    public CameraNodeEditor Nodes { get; }
    public TrajectoryRecorder Recorder { get; }
    public XcpProjectFiles Files { get; }
    public TimelineSync Sync { get; }
    public TimelineBake Bake { get; }
    public SceneStepSession Render { get; }
    public string Status { get; private set; } = "";
    public bool StatusIsError { get; private set; }
    public bool LookThrough { get; private set; }
    public bool CanLookThrough => _brio.IsConnected && Composition.Composer != null;
    public string LookThroughTooltip => !_brio.IsConnected ? I18n.T("preview.need_brio")
        : Composition.Composer == null ? I18n.T("preview.need_node") : I18n.T("preview.tip");

    public EditorSession(ITargetManager targets, IClientState clientState, IPluginLog log, BrioBridge brio, BoneSource bones,
        ViewportFrameSource frames, RenderPhysics physics)
    {
        _targets = targets;
        _log = log;
        _brio = brio;
        _bones = bones;
        Playback = new EditorPlayback(Timeline, brio, bones, () => clientState.IsGPosing, SetStatus, Try);
        Composition = new CameraComposition(Timeline, bones, bones, log);
        Nodes = new CameraNodeEditor(Timeline, Composition, Playback, targets, bones, log, SetStatus);
        Recorder = new TrajectoryRecorder(Timeline, bones, Playback, SetStatus, Try);
        Sync = new TimelineSync(brio, log)
        {
            Clock = Playback.ReadBoundClock,
            ClockNameProvider = () => Playback.SourceName,
            ClockCycle = () => Playback.Cycle,
            ClockGeneration = () => Playback.ClockGeneration,
            Base = () => CameraCapture.TryGetBase(_targets, out var pos, out var rot, out _, out _) ? (pos, rot) : null,
        };
        Playback.SourceChanging += UnbindOnSourceChange;
        Bake = new TimelineBake(brio, log);
        Files = new XcpProjectFiles(this, targets, bones, brio, log);
        Render = new SceneStepSession(this, brio, bones, targets, frames, physics, log);
        I18n.LanguageChanged += OnLanguageChanged;
    }

    public void Update(bool gpose, float dt)
    {
        _bones.NewTick();
        NodeRange.Center = gpose && CameraCapture.TryGetBase(_targets, out var pos, out _, out _, out _) ? pos : null;
        if(Render.Active)
        {
            Render.Tick(gpose);
            if(gpose) return;
        }
        if(!gpose)
        {
            if(_wasGpose)
            {
                Playback.ResetClock();
                UnbindOnSourceChange();
            }
            _wasGpose = false;
            Recorder.AbortOnGposeExit();
            return;
        }
        _wasGpose = true;

        Playback.UpdateClock(dt);
        RebuildPathIfNeeded();
        Playback.UpdatePlayhead(Sync.Bound);
        Recorder.TickRecording();
        if(LookThrough && Composition.Composer is { } composer) UpdatePreview(composer);
        try { Sync.Tick(Composition.Composer?.DurationSec ?? 0); }
        catch(Exception ex) { _log.Warning(ex, "TimelineSync tick failed"); }
    }

    public void RebuildPathIfNeeded()
    {
        if(!Composition.RebuildIfNeeded() || !Sync.Bound) return;
        try
        {
            if(Composition.ExportComposer(out _) is not { } export) return;
            Sync.StartFrame = export.FirstFrame;
            Sync.Refresh(export);
        }
        catch(Exception ex) { _log.Warning(ex, "TimelineSync refresh failed"); }
    }

    public void BindXat()
    {
        if(Playback.Source == PlaybackSource.Vivacity && Playback.SyncFps && Timeline.Fps != _brio.TimelineFps)
        {
            Playback.AlignToVivacity();
            RebuildPathIfNeeded();
        }
        Playback.SyncImportedVivacityLength();
        if(!Composition.ActiveSpacesAvailable(out var missing))
            throw new InvalidOperationException(I18n.T("space.err_missing_actor", missing));
        var export = Composition.ExportComposer(out var warning)
            ?? throw new InvalidOperationException(I18n.T("status.export_need_node"));
        Sync.StartFrame = Timeline.FirstFrame;
        Sync.Bind(export);
        SetStatus(I18n.T("brio.xat_bound_status", Playback.SourceName) + (warning.Length > 0 ? " " + warning : ""), warning.Length > 0);
    }

    public void BakeToCamera(BrioBridge.FreeCam camera)
    {
        RebuildPathIfNeeded();
        if(!Composition.ActiveSpacesAvailable(out var missing))
            throw new InvalidOperationException(I18n.T("space.err_missing_actor", missing));
        var composer = Composition.ExportComposer(out var warning)
            ?? throw new InvalidOperationException(I18n.T("status.export_need_node"));
        Bake.Bake(camera, composer, Vector3.Zero, Quaternion.Identity);
        SetStatus(Bake.Status + (warning.Length > 0 ? " " + warning : ""), warning.Length > 0);
    }

    public void UndoBake()
    {
        if(!Bake.CanUndo) return;
        Bake.Undo();
        SetStatus(Bake.Status, false);
    }

    public void UnbindXat()
    {
        Sync.Unbind();
        Playback.ResetClock();
        SetStatus(I18n.T("brio.xat_unbound_status"), false);
    }

    private void UnbindOnSourceChange()
    {
        if(Sync.Bound) Sync.Unbind();
    }

    public void SetLookThrough(bool enabled)
    {
        if(!CanLookThrough) { LookThrough = false; return; }
        LookThrough = enabled;
        _lookSynced = null;
        _lookBasis = null;
        if(LookThrough && !_brio.CurrentCameraIsFree)
        {
            LookThrough = false;
            SetStatus(I18n.T("preview.need_free_cam"), true);
        }
    }

    private void UpdatePreview(ShotComposer composer)
    {
        if(!_brio.IsConnected) return;
        if(!composer.TrySpaceAt(Timeline.Playhead, out var basis))
        {
            if(_lookBasis != null || _lookSynced != null)
            {
                _lookSynced = null;
                _lookBasis = null;
                SetStatus(I18n.T("space.err_missing_preview"), true);
            }
            return;
        }
        // A paused preview leaves the view free unless tracking owns rotation or the bound actor moved.
        if(!composer.Tracking && _lookSynced is float last && last == Timeline.Playhead &&
            _lookBasis is SpaceBasis prev && prev.ApproximatelyEquals(basis)) return;
        _lookSynced = Timeline.Playhead;
        _lookBasis = basis;
        var pose = composer.Sample(Timeline.Playhead);
        if(!XcpMath.IsFinite(pose.Pos) || !XcpMath.IsFinite(pose.Rot) || !float.IsFinite(pose.Fov)) return;
        if(!ApplyCamera(pose))
        {
            LookThrough = false;
            SetStatus(I18n.T("preview.need_free_cam_live"), true);
        }
    }

    internal bool ApplyCamera(XcpFrame pose, bool render = false)
    {
        var position = NodeRange.ClampWorld(pose.Pos);
        var (yaw, pitch, roll) = FreeCamMath.FromWorldRotation(Quaternion.Normalize(pose.Rot));
        return _brio.SetCurrentFreeCamPose(position, yaw, pitch, roll, render ? pose.Fov : pose.Fov - Bake.BaseFov);
    }

    public void ImportedProject()
    {
        Playback.ImportedProject();
        _lookSynced = null;
        _lookBasis = null;
        Nodes.Selected = null;
        Composition.Invalidate();
        RebuildPathIfNeeded();
    }

    public void RestoreHistory(bool redo)
    {
        long revision = Timeline.Revision;
        int length = Timeline.Length;
        if(redo) Timeline.Redo(); else Timeline.Undo();
        if(Timeline.Revision == revision) return;
        _lookSynced = null;
        _lookBasis = null;
        Nodes.Selected = null;
        Playback.RestoredProject(length);
    }

    public void StepPlayhead(int direction)
    {
        var frames = Timeline.Keys.Select(k => k.Frame).Concat(Composition.Composer?.CutFrames ?? []).Distinct().OrderBy(f => f);
        int current = (int)MathF.Round(Timeline.Playhead);
        int? next = direction > 0 ? frames.Where(f => f > current).Cast<int?>().FirstOrDefault()
            : frames.Where(f => f < current).Cast<int?>().LastOrDefault();
        Playback.SeekPlayhead(next ?? Math.Clamp(current + direction, 0, Timeline.Length));
        if(Timeline.Keys.FirstOrDefault(x => x.Frame == (int)Timeline.Playhead) is { } key) Nodes.Selected = key;
    }

    public void Try(Action action)
    {
        try { action(); }
        catch(Exception ex)
        {
            var cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            SetStatus(I18n.T("status.action_failed", cause.Message), true);
            _log.Error(cause, "XcpCam action failed");
        }
    }

    public void SetStatus(string status, bool error)
    {
        Status = status;
        StatusIsError = error;
    }

    private void OnLanguageChanged() => SetStatus("", false);

    public void Dispose()
    {
        Render.Dispose();
        I18n.LanguageChanged -= OnLanguageChanged;
        Playback.SourceChanging -= UnbindOnSourceChange;
        try { Sync.Unbind(); } catch(Exception ex) { _log.Warning(ex, "XAT unbind failed during unload"); }
        try { Playback.ReleaseAnimFreeze(); } catch(Exception ex) { _log.Warning(ex, "Animation speed restore failed during unload"); }
    }
}
