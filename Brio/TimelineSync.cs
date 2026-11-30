using Dalamud.Plugin.Services;
using System;
using System.IO;
using System.Numerics;
using XcpCam.Core;

namespace XcpCam.BrioInterop;

/// <summary>
/// Mode 1: play the .xcp in Brio's own XAT player whenever the bound clock plays — either Brio's Vivacity
/// timeline or the target's animation scrub bar (see <see cref="ClockSource"/>).
/// Brio's XAT player runs on its own Stopwatch and cannot seek, so we can only start it from the beginning:
/// when the clock starts / crosses <see cref="StartFrame"/> / wraps around (loop), and stop it when the clock
/// stops or pauses.
/// </summary>
public sealed class TimelineSync
{
    private readonly BrioBridge _brio;
    private readonly IPluginLog _log;
    private readonly BrioCutsceneBinding _binding;

    public bool Bound => _binding.Bound;
    /// <summary>Start position on the bound clock, in that clock's frames (timeline frames at the clock's fps).</summary>
    public int StartFrame;
    public string Status { get; private set; } = "";
    public string TempFile { get; } = Path.Combine(Path.GetTempPath(), "XcpCam_timeline_sync.xcp");

    /// <summary>Supplies (isPlaying, timeInFrames, fps) of whatever the camera timeline is bound to.</summary>
    public Func<(bool playing, double frame, int fps)>? Clock;
    public Func<string>? ClockNameProvider;
    public string ClockName => ClockNameProvider?.Invoke() ?? I18n.T("topbar.tab_timeline");
    public Func<bool>? ClockCycle;
    public Func<long>? ClockGeneration;
    private long _lastGeneration;

    private bool _wasPlaying;
    private double _lastTime;
    private bool _startedThisRun;

    /// <summary>Path time (seconds) currently being played through the sync, or null.</summary>
    public float? PlayheadSec { get; private set; }
    private DateTime _cutsceneStartUtc;

    public TimelineSync(BrioBridge brio, IPluginLog log)
    {
        _brio = brio;
        _log = log;
        _binding = new(() => brio.LiveCutscene);
    }

    private (bool playing, double frame, int fps) Read() =>
        Clock?.Invoke() ?? (_brio.TimelineIsPlaying, _brio.TimelineTime, _brio.TimelineFps);

    /// <summary>Current GPose target (world position / rotation); .xcp frames are written relative to it.</summary>
    public Func<(Vector3 pos, Quaternion rot)?>? Base;

    public void Bind(ShotComposer comp)
    {
        if(Bound && !CheckBinding()) throw new InvalidOperationException(Status);
        if(TryBind(comp)) return;

        CheckBinding();
        throw new InvalidOperationException(I18n.T(_brio.LiveCutscene == null ? "brio.bridge.xat_unavailable" : "brio.sync.replaced"));
    }

    private bool TryBind(ShotComposer comp)
    {
        var player = _brio.LiveCutscene;
        if(player == null) return false;
        var previous = player.CameraPath;
        bool rebind = Bound;

        var target = Base?.Invoke() ?? throw new InvalidOperationException(I18n.T("brio.sync.need_gpose_target"));
        var frames = XcpMath.ToRelative(comp.BakeXcp(PathBuilder.Fps), target.pos, target.rot);
        XcpWriter.Write(TempFile, frames);
        var file = _brio.ReadCutsceneFile(TempFile);
        var clock = Read();
        long generation = ClockGeneration?.Invoke() ?? 0;
        string clockName = ClockName;
        string status = I18n.T("brio.sync.bound", frames.Count, $"{comp.DurationSec:0.00}", comp.CutFrames.Count, clockName, StartFrame);

        if(!_binding.TryInstall(player, previous, file, rebind)) return false;

        _wasPlaying = clock.playing;
        _lastTime = clock.frame;
        _lastGeneration = generation;
        ResetPlayback();
        Status = status;
        _log.Info($"TimelineSync bound to {clockName}, {frames.Count} frames, start frame {StartFrame}");
        return true;
    }

    /// <summary>Re-bake after the keys changed while bound.</summary>
    public void Refresh(ShotComposer comp)
    {
        if(CheckBinding() && !TryBind(comp)) CheckBinding();
    }

    public void Unbind()
    {
        try { _binding.Unbind(); }
        finally
        {
            ResetPlayback();
            Status = I18n.T("brio.sync.unbound");
        }
    }

    private bool CheckBinding()
    {
        switch(_binding.Ownership)
        {
            case CutsceneOwnership.Owned:
                return true;
            case CutsceneOwnership.Disconnected:
                PlayheadSec = null;
                Status = I18n.T("brio.sync.paused_disconnected");
                break;
            case CutsceneOwnership.Replaced:
                _binding.Forget();
                ResetPlayback();
                Status = I18n.T("brio.sync.replaced");
                break;
        }
        return false;
    }

    private void ResetPlayback()
    {
        PlayheadSec = null;
        _startedThisRun = false;
    }

    /// <summary>Call every framework tick.</summary>
    public void Tick(float pathDuration)
    {
        if(!CheckBinding()) return;

        var (playing, time, fps) = Read();
        long generation = ClockGeneration?.Invoke() ?? 0;
        bool seeked = generation != _lastGeneration;
        bool wrapped = playing && !seeked && ((ClockCycle?.Invoke() ?? false) || (_wasPlaying && time + 0.5 < _lastTime));
        if(!CheckBinding()) return;

        if(seeked)
        {
            _binding.Stop();
            _startedThisRun = false;
            _lastTime = time;
        }
        _lastGeneration = generation;

        if(playing)
        {
            if(wrapped)
            {
                _startedThisRun = false;
                _binding.Stop();
            }

            bool crossed = TransportMath.CrossedXatStart(wrapped, _wasPlaying, _startedThisRun,
                _lastTime, time, StartFrame, fps);

            if(crossed && !_startedThisRun && _binding.Restart())
            {
                _startedThisRun = true;
                _cutsceneStartUtc = DateTime.UtcNow;
            }
        }
        else if(_wasPlaying)
        {
            _binding.Stop();
            _startedThisRun = false;
        }

        PlayheadSec = playing && _startedThisRun
            ? Math.Clamp((float)(DateTime.UtcNow - _cutsceneStartUtc).TotalSeconds, 0f, pathDuration)
            : null;

        if(playing && _brio.CurrentCameraIsFree)
            Status = I18n.T("brio.sync.free_cam_warn");
        else
            Status = playing
                ? (_startedThisRun ? I18n.T("brio.sync.playing_started") : I18n.T("brio.sync.waiting_start", ClockName, StartFrame))
                : I18n.T("brio.sync.waiting_play", ClockName);

        _wasPlaying = playing;
        _lastTime = time;
    }
}
