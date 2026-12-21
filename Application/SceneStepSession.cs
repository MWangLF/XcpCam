using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Dalamud.Plugin.Services;
using XcpCam.BrioInterop;
using XcpCam.Core;
using XcpCam.Rendering;

namespace XcpCam.Application;

internal sealed record RenderRequest(RenderSchedule Schedule, string Path, uint Viewport, bool BindSource, bool Stress);

/// <summary>All scene access runs on Framework.Update. A read or encode never advances simulation time.</summary>
internal sealed class SceneStepSession(EditorSession editor, BrioBridge brio, BoneSource bones, ITargetManager targets,
    ViewportFrameSource frames, RenderPhysics physics, IPluginLog log) : IDisposable
{
    private RenderRequest? _request;
    private RenderCursor? _cursor;
    private readonly Stopwatch _elapsed = new(), _progress = new();
    private bool _cancel;
    private Timer? _watchdog;
    private long _lastProgress;
    private volatile string _stage = "idle";
    private volatile int _frame;
    private string Diagnostics => $"frame={_frame} stage={_stage} gpu={_capture?.Stage} encoder={_output?.Stage}";
    private SceneClock? _clock;
    private RenderPhysics.Lease? _physics;
    private IDisposable? _controls;
    private RenderMemoryGuard? _memory;
    private BrioBridge.RenderLease? _lease;
    private RenderActors? _actors;
    private RenderMotionProbe? _motion;
    private VideoOutput? _output;
    private ViewportFrameSource.Capture? _capture;
    private long _readStarted;
    private VideoFrame? _probe;
    private double _probeUntil;
    private int _stable, _blackReads;
    private bool _submitted;
    private float _oldPlayhead;
    private long _revision;
    private XcpFrame _pose;
    public bool Active => _request != null;
    public int Written => _cursor?.Written ?? 0;
    public int Total => _request?.Schedule.Count ?? 0;
    public double Elapsed => _elapsed.Elapsed.TotalSeconds;
    public bool PreRolling => _cursor?.Step < 0;

    public void Queue(RenderRequest request)
    {
        if(Active) return;
        _request = request;
        _cancel = false;
        _stage = "queued";
        _frame = 0;
        _elapsed.Restart();
    }

    public void Cancel() => _cancel = true;

    public void Draw()
    {
        if(!_cancel) _capture?.Draw();
    }

    private void Progress()
    {
        _frame = Written;
        Volatile.Write(ref _lastProgress, Environment.TickCount64);
        _progress.Restart();
    }

    // A stalled Present can prevent the usual tick timeout from running. Only read managed
    // diagnostics here. The framework thread alone can release the clock and GPU resources.
    private void WatchProgress(object? state)
    {
        long delay = Environment.TickCount64 - Volatile.Read(ref _lastProgress);
        if(delay >= 5000 && _watchdog != null)
            log.Warning($"Render waiting {delay}ms: {Diagnostics}");
    }

    private void Start(RenderRequest job)
    {
        if(editor.Sync.Bound || editor.Recorder.IsRecording || editor.Composition.Composer == null ||
            editor.Timeline.Fps != job.Schedule.ProjectFps || job.Schedule.End > editor.Timeline.Length)
            throw new InvalidOperationException(I18n.T("render.require"));
        var plan = job.Schedule;
        _revision = editor.Timeline.Revision;
        _oldPlayhead = editor.Timeline.Playhead;
        _cursor = new RenderCursor(plan);
        Progress();
        _stage = "setup";
        _watchdog = new Timer(WatchProgress, null, 5000, 5000);
        _capture = new ViewportFrameSource.Capture(job.Viewport);
        log.Info($"Render start: {plan.Count} frames @ {plan.Fps} fps, simulation {plan.Rate} Hz, " +
            $"{plan.SubstepMultiplier}x ({plan.StepsPerFrame} steps/frame), range [{plan.Start},{plan.End}) @ {plan.ProjectFps} fps");
        double last = plan.Seconds((plan.Count - 1) * plan.StepsPerFrame);
        var source = job.BindSource ? editor.Playback.Source : (PlaybackSource?)null;
        _lease = new BrioBridge.RenderLease(brio, source == PlaybackSource.Vivacity, last);
        _actors = new RenderActors(bones, brio, source == PlaybackSource.Animation ? editor.Playback : null, last);
        _output = new VideoOutput(job.Path, plan);
        _clock = new SceneClock();
        _physics = physics.Acquire(plan);
        _controls = frames.HideControls();
        _lease.Start();
        _actors.Start();
        ScheduleStep(plan, _cursor);
    }

    private void ScheduleStep(RenderSchedule plan, RenderCursor cursor)
    {
        Progress();
        _stage = "simulation";
        double time = plan.Seconds(cursor.Step);
        editor.Timeline.Playhead = (float)plan.ProjectFrame(cursor.Step);
        _lease!.Apply(time);
        _actors!.Apply(time);
        bones.NewTick();
        ApplyPose();
        _physics!.Schedule(plan.PhysicsDue(cursor.Step));
        _clock!.Schedule(cursor.ExpectedDelta);
    }

    private void ApplyPose()
    {
        var composer = editor.Composition.Composer!;
        if(!composer.TrySpaceAt(editor.Timeline.Playhead, out _))
            throw new InvalidOperationException(I18n.T("space.err_missing_render"));
        _pose = composer.Sample(editor.Timeline.Playhead);
        if(!XcpMath.IsFinite(_pose.Pos) || !XcpMath.IsFinite(_pose.Rot) || _pose.Rot.LengthSquared() < 1e-8f ||
            !float.IsFinite(_pose.Fov) || Vector3.Distance(NodeRange.ClampWorld(_pose.Pos), _pose.Pos) > 0.001f || !editor.ApplyCamera(_pose, render: true))
            throw new InvalidOperationException(I18n.T("render.camera"));
    }

    private bool CameraReady()
    {
        if(!CameraCapture.TryCapture(targets, out var snap, out _) || snap == null) return false;
        return Vector3.Distance(snap.WorldPos, _pose.Pos) < 0.003f &&
            MathF.Abs(Quaternion.Dot(snap.WorldRot, Quaternion.Normalize(_pose.Rot))) > 0.999999f &&
            MathF.Abs(snap.FovProjection - _pose.Fov) < 0.0005f;
    }

    public void Tick(bool gpose)
    {
        if(_request is not { } job) return;
        try
        {
            if(!gpose || _cancel) { Stop(I18n.T("render.cancelled"), false); return; }
            _memory ??= new RenderMemoryGuard();
            _memory.Check();
            if(_cursor == null) { Start(job); return; }
            if(_capture!.Requested && Environment.TickCount64 - _readStarted >= 10000)
                throw new TimeoutException(I18n.T("render.gpu_timeout"));
            if(_progress.Elapsed.TotalSeconds > 60) throw new TimeoutException(I18n.T("render.timeout"));
            if(editor.Timeline.Revision != _revision) throw new InvalidOperationException(I18n.T("render.changed"));
            _lease!.Check();
            bool held = _cursor.WaitingForImage || _cursor.Done;
            int simulatedStep = _cursor.Step;
            _cursor.Observe(_clock!.Observe());
            _actors!.Observe(held);
            if(!held && simulatedStep >= 0)
                (_motion ??= new RenderMotionProbe(bones, targets, log)).Sample(output: false);
            bool finished = _output!.Finished;
            if(_cursor.WaitingForImage)
            {
                if(!held)
                {
                    // Live bone targets are valid after the native step. Settle the new camera at zero delta.
                    _stage = "camera";
                    ApplyPose();
                    _stable = 0;
                }
                else PumpFrame(job, _cursor);
            }
            if(_cursor.Done && finished)
            {
                _output.Publish();
                log.Info($"Rendered {Written} frames @ {job.Schedule.Fps} fps in {Elapsed:F2}s");
                Stop(I18n.T("render.done", Written, job.Path), false);
                return;
            }
            if(_cursor.WaitingForImage || _cursor.Done)
            {
                _physics!.Schedule(false);
                _clock.Schedule(0);
            }
            else ScheduleStep(job.Schedule, _cursor);
        }
        catch(Exception ex)
        {
            log.Error(ex, $"Render stopped at output {Written}, step {_cursor?.Step}: {Diagnostics}");
            Stop(I18n.T("render.failed", Written, ex.GetBaseException().Message), true);
        }
    }

    private void PumpFrame(RenderRequest job, RenderCursor cursor)
    {
        if(!CameraReady())
        {
            if(_stable > 0 || _progress.Elapsed.TotalSeconds > 3)
            {
                CameraCapture.TryCapture(targets, out var actual, out var reason);
                log.Warning($"Render camera F{Written}: expected {_pose.Pos} {_pose.Rot} {_pose.Fov}, observed {actual?.WorldPos} {actual?.WorldRot} {actual?.FovRender} / {actual?.FovProjection} {reason}");
                throw new InvalidOperationException(I18n.T("render.camera"));
            }
            ApplyPose();
            return;
        }
        if(_submitted)
        {
            if(_output!.Written == Written) return;
            cursor.Commit(_output.Written - 1);
            _submitted = false;
            if(cursor.Done) { _stage = "finalize"; Progress(); }
            if(Written is 1 or 25 || Written % 120 == 0)
                log.Info($"Render progress: {Written}/{Total} encoded in {Elapsed:F2}s");
            return;
        }
        if(++_stable < (Written == 0 ? 5 : 2) || Elapsed < _probeUntil) return;
        _stage = "readback";
        if(!_capture!.Requested) _readStarted = Environment.TickCount64;
        var image = _capture.RequestOrTake();
        if(image == null) return;
        if(image.IsBlack())
        {
            log.Warning($"Empty viewport at F{Written}, read {_blackReads + 1}");
            if(++_blackReads >= 8) throw new InvalidOperationException(I18n.T("render.black"));
            return;
        }
        _blackReads = 0;
        bool stress = job.Stress && Written == Total / 2;
        if(_probe == null && (Written == 0 || stress))
        {
            // The ordinary output reuses one array. Only the two hold checks need an independent baseline.
            _probe = image with { Pixels = (byte[])image.Pixels.Clone() };
            _stage = "hold-check";
            if(Written == 0) log.Info($"Render source: {image.Width}x{image.Height} DXGI {_capture.Format}");
            _probeUntil = Elapsed + (stress ? 3 : 0.75);
            return;
        }
        if(_probe != null)
        {
            double changed = _probe.ChangedFraction(image);
            log.Info($"Held output {Written}: {changed:P3} pixels changed");
            if(changed > 0.005) throw new InvalidOperationException(I18n.T("render.drift", changed * 100));
            _probe = null;
        }
        _motion?.Sample(output: true);
        _stage = "encode";
        _output!.Submit(Written, image);
        _submitted = true;
    }

    private void Stop(string status, bool error)
    {
        _elapsed.Stop();
        void Release(IDisposable? resource)
        {
            try { resource?.Dispose(); }
            catch(Exception ex) { log.Error(ex, "Render cleanup failed"); status += " · " + ex.Message; error = true; }
        }
        _stage = "cleanup";
        _cancel = true;
        Release(_clock);
        Release(_physics);
        _physics = null;
        Release(_controls);
        _controls = null;
        Release(_actors);
        Release(_lease);
        if(_cursor != null) editor.Timeline.Playhead = _oldPlayhead;
        Release(_output);
        Release(_capture);
        Release(_memory);
        Release(_watchdog);
        _watchdog = null;
        _memory = null;
        _request = null;
        _cursor = null;
        _clock = null;
        _lease = null;
        _actors = null;
        _motion?.Report();
        _motion = null;
        _output = null;
        _capture = null;
        _probe = null;
        _probeUntil = 0;
        _blackReads = 0;
        _submitted = false;
        editor.SetStatus(status, error);
    }

    public void Dispose()
    {
        if(Active) Stop(I18n.T("render.cancelled"), false);
    }
}
