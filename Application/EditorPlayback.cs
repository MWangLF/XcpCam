using System;
using Dalamud.Game.ClientState.Objects.Types;
using XcpCam.Core;
using XcpCam.BrioInterop;

namespace XcpCam.Application;

internal enum PlaybackSource { Vivacity, Animation }

internal sealed class EditorPlayback
{
    private readonly CamTimeline _tl;
    private readonly BrioBridge _brio;
    private readonly BoneSource _bones;
    private readonly Func<bool> _isGpose;
    private readonly Action<string, bool> _setStatus;
    private readonly Action<Action> _tryAction;
    private readonly AnimationClock _anim;
    private readonly AnimationSpeedLease _animationSpeed;
    private int _actorIndex = -1;
    private long _clockEpoch;
    private bool _animationLoop = true, _transportOwned, _importedVivacityPending;
    private bool? _lastBaseOverride;
    private AnimationIdentity _lastAnimationIdentity;

    public PlaybackSource Source { get; private set; }
    public string AnimationActorName { get; private set; } = "";
    public int AnimationActorIndex => _actorIndex;
    public bool SyncFps { get; set; } = true;
    public bool SyncLength { get; set; } = true;
    public bool FollowPlayhead { get; set; }
    public bool DrivePlayhead { get; set; }
    public bool FreezeWhileScrubbing { get; set; } = true;
    public bool AnimationAvailable => _anim.Available;
    public bool AnimationPlaying => _anim.IsPlaying;
    public float AnimationTime => _anim.Time;
    public float AnimationDuration => _anim.Duration;
    public string AnimationStatus => _anim.Status;
    public bool Cycle => Source == PlaybackSource.Animation && _anim.Wrapped;
    public long ClockGeneration => _clockEpoch + (Source == PlaybackSource.Animation ? _anim.Generation : 0);
    public string PlayTooltip => I18n.T(Source == PlaybackSource.Animation ? "transport.play_anim_tip" : "transport.play_vivacity_tip");
    public event Action? SourceChanging;

    public EditorPlayback(CamTimeline timeline, BrioBridge brio, BoneSource bones, Func<bool> isGpose,
        Action<string, bool> setStatus, Action<Action> tryAction)
    {
        _tl = timeline;
        _brio = brio;
        _bones = bones;
        _isGpose = isGpose;
        _setStatus = setStatus;
        _tryAction = tryAction;
        _anim = new AnimationClock(ResolveAnimationActor);
        _animationSpeed = new AnimationSpeedLease(brio);
    }

    public IGameObject? ResolveAnimationActor() => _bones.Resolve(AnimationActorName, ref _actorIndex);

    private static string SourceLabel(PlaybackSource source)
        => I18n.T(source == PlaybackSource.Vivacity ? "brio.source.vivacity" : "brio.source.animation");

    public string SourceName => SourceLabel(Source);
    public bool SourceAvailable => _isGpose() && _brio.IsConnected
        && (Source == PlaybackSource.Vivacity || _anim.Available);
    private bool FollowingSource => FollowPlayhead && SourceAvailable;
    public bool SourcePlaying => SourceAvailable && (Source == PlaybackSource.Vivacity ? _brio.TimelineIsPlaying : _anim.IsPlaying);
    private double SourceFrame => Source == PlaybackSource.Vivacity
        ? TransportMath.ConvertFrame(_brio.TimelineTime, _brio.TimelineRate, _tl.Fps)
        : _anim.Time * _tl.Fps;
    private int? SourceLengthFrames => !SourceAvailable ? null : Source == PlaybackSource.Vivacity
        ? (int)Math.Ceiling(TransportMath.ConvertFrame(_brio.FrameMax, _brio.TimelineRate, _tl.Fps))
        : (int)Math.Ceiling(_anim.Duration * _tl.Fps);

    /// <summary>Length follows the bound source: Vivacity two-way, the animation scrubber read-only.</summary>
    public bool LengthFromAnimation => SyncLength && SourceAvailable && Source == PlaybackSource.Animation;
    public bool LengthFromVivacity => SyncLength && SourceAvailable && Source == PlaybackSource.Vivacity;

    private void SyncLengthFromSource()
    {
        if(SourceLengthFrames is int length && length > 0) _tl.Length = Math.Max(_tl.LastFrame, length);
    }

    /// <summary>Sets the timeline length; when bound to Vivacity also writes Brio's FrameMax.</summary>
    public void SetTimelineLength(int frames)
    {
        if(LengthFromAnimation) return; // the animation's own duration is authoritative
        frames = Math.Clamp(frames, 1, Math.Max(100000, _tl.Length));
        _tl.Length = frames;
        if(LengthFromVivacity) WriteVivacityLength(frames);
    }

    private void WriteVivacityLength(int frames)
    {
        int brioFrames = (int)Math.Round(TransportMath.ConvertFrame(frames, _tl.Fps, _brio.TimelineRate));
        _brio.FrameMax = Math.Max(_brio.FrameMin + 1, brioFrames);
    }

    public void AlignToVivacity()
    {
        int fps = _brio.TimelineFps;
        _tl.SetFps(fps);
        if(LengthFromVivacity) WriteVivacityLength(_tl.Length);
        _setStatus(I18n.T("status.vivacity_fps_synced", fps), false);
    }

    public void SyncImportedVivacityLength()
    {
        if(!_importedVivacityPending || !LengthFromVivacity) return;
        WriteVivacityLength(_tl.Length);
        _importedVivacityPending = false;
    }

    /// <summary>Grows the timeline to include <paramref name="frame"/> (captures/duplicates past the end).</summary>
    public void EnsureLength(int frame)
    {
        if(frame > _tl.Length) SetTimelineLength(frame);
    }

    // XAT's start frame and clock use camera-editor frames, regardless of Brio's own rate.
    public (bool playing, double frame, int fps) ReadBoundClock()
        => (SourcePlaying, SourceAvailable ? SourceFrame : 0, _tl.Fps);

    private void ValidateAnimationCommand()
    {
        if(_anim.MatchesCurrent()) return;
        ReleaseAnimFreeze();
        _anim.Reset();
        _lastAnimationIdentity = default;
        _transportOwned = false;
        _clockEpoch++;
        throw new InvalidOperationException(I18n.T("status.anim_changed_retry"));
    }

    private void DriveSourceTo(float frame)
    {
        if(!SourceAvailable) throw new InvalidOperationException(I18n.T("status.source_unavailable", SourceName));
        if(Source == PlaybackSource.Vivacity)
        {
            double f = TransportMath.ConvertFrame(frame, _tl.Fps, _brio.TimelineRate);
            _brio.SetTimelineTime(Math.Clamp(f, _brio.FrameMin, _brio.FrameMax));
            _clockEpoch++;
            return;
        }
        ValidateAnimationCommand();
        if(FreezeWhileScrubbing)
        {
            if(!_animationSpeed.Pause(_anim.Sample.Identity.Actor)) throw new InvalidOperationException(I18n.T("status.anim_freeze_failed"));
            _anim.Pause();
        }
        if(!_anim.Seek(frame / _tl.Fps)) throw new InvalidOperationException(I18n.T("status.anim_seek_failed"));
    }

    public void ReleaseAnimFreeze() => _animationSpeed.Release();

    public void SetSourcePlaying(bool play)
    {
        if(!SourceAvailable) throw new InvalidOperationException(I18n.T("status.source_unavailable", SourceName));
        if(Source == PlaybackSource.Animation) ValidateAnimationCommand();

        if(Source == PlaybackSource.Vivacity)
        {
            if(play)
            {
                double frame = TransportMath.ConvertFrame(_tl.Playhead, _tl.Fps, _brio.TimelineRate);
                _brio.SetTimelineTime(TransportMath.PlayPosition(frame, _brio.FrameMin, _brio.FrameMax));
                _clockEpoch++;
            }
            _brio.SetTimelinePlaying(play);
        }
        else if(play)
        {
            float seconds = (float)TransportMath.PlayPosition(_tl.Playhead / _tl.Fps, 0, _anim.Duration);
            if(!_anim.Seek(seconds) || !_animationSpeed.Play(_anim.Sample.Identity.Actor))
                throw new InvalidOperationException(I18n.T("status.anim_play_failed"));
            _anim.Play();
        }
        else
        {
            if(!_animationSpeed.Pause(_anim.Sample.Identity.Actor)) throw new InvalidOperationException(I18n.T("status.anim_pause_failed"));
            _anim.Pause();
        }
        _transportOwned = true;
        _tl.Playhead = (float)SourceFrame;
    }

    public void SeekPlayhead(float frame)
    {
        _tl.Playhead = Math.Clamp(frame, 0, _tl.Length);
        if((FollowingSource || DrivePlayhead || _transportOwned) && SourceAvailable)
            _tryAction(() => DriveSourceTo(_tl.Playhead));
    }

    public void TogglePlay() => _tryAction(() => SetSourcePlaying(!SourcePlaying));

    public void StopTransport() => _tryAction(() =>
    {
        if(!SourceAvailable) throw new InvalidOperationException(I18n.T("status.source_unavailable_short", SourceName));
        if(Source == PlaybackSource.Animation) ValidateAnimationCommand();
        if(Source == PlaybackSource.Vivacity)
        {
            _brio.StopTimeline();
            _clockEpoch++;
        }
        else
        {
            if(!_animationSpeed.Pause(_anim.Sample.Identity.Actor)) throw new InvalidOperationException(I18n.T("status.anim_freeze_failed_short"));
            if(!_anim.Seek(0)) throw new InvalidOperationException(I18n.T("status.anim_stop_failed"));
            _anim.Stop();
        }

        _transportOwned = true;
        _tl.Playhead = (float)SourceFrame;
    });

    public bool CurrentLoop => Source == PlaybackSource.Vivacity && _brio.IsConnected ? _brio.TimelineLoop : _animationLoop;

    public void SetLoop(bool loop)
    {
        if(Source == PlaybackSource.Vivacity) _brio.TimelineLoop = loop;
        else _animationLoop = loop;
    }

    public void SetAnimationActor(string name, int index)
    {
        if(name == AnimationActorName && index == _actorIndex) return;
        SourceChanging?.Invoke();
        ResetClock();
        AnimationActorName = name; _actorIndex = index;
        _setStatus(I18n.T("status.anim_actor_changed", name.Length > 0 ? name : I18n.T("brio.actor_current_gpose")), false);
    }

    public void SetSource(PlaybackSource s)
    {
        if(s == Source) return;
        SourceChanging?.Invoke();
        ResetClock();
        Source = s;
        _setStatus(I18n.T("status.source_changed", SourceName), false);
    }

    public void UpdateClock(float dt)
    {
        if(Source == PlaybackSource.Animation)
        {
            // An external speed edit (Brio freeze / un-freeze, also "all actors") ends only our speed lease; the
            // timeline keeps following the animation, so it pauses and resumes with it.
            if(_animationSpeed.Active) _animationSpeed.OwnsCurrentValue();
            bool mayAdvance = true;
            bool? baseOverride = null;
            var bound = ResolveAnimationActor();
            var actor = bound == null ? null : _brio.GetAnimationActor(bound.Address);
            if(actor != null)
            {
                if(_brio.TryAnimationSpeed(actor, out _, out float speed)) mayAdvance = speed > 0;
                baseOverride = _brio.HasBaseOverride(actor);
            }
            _anim.Update(dt, _animationLoop, mayAdvance);
            if(_lastAnimationIdentity != default && (!_anim.Available || _lastAnimationIdentity != _anim.Sample.Identity))
            {
                ReleaseAnimFreeze();
                _clockEpoch++;
                if(_anim.Available && baseOverride == true)
                {
                    // Brio "Play all Animations" / Play restarted the bound character's animation: follow it from its start
                    _transportOwned = true;
                }
                else
                {
                    _transportOwned = false;
                    if(baseOverride == false && _lastBaseOverride == true)
                    {
                        // Brio "Stop all Animations" / Stop: back to the start, ready to play again
                        _tl.Playhead = 0;
                        _setStatus(I18n.T("status.brio_stopped_anim"), false);
                    }
                }
            }
            // the bound character's animation started moving (Brio play / un-freeze): the timeline follows it
            else if(!_transportOwned && baseOverride == true && _anim.IsPlaying)
                _transportOwned = true;
            _lastAnimationIdentity = _anim.Available ? _anim.Sample.Identity : default;
            if(baseOverride != null) _lastBaseOverride = baseOverride;
            if(_anim.MustFreeze)
            {
                if(_animationSpeed.Pause(_anim.Sample.Identity.Actor) && _anim.FreezeAtEnd())
                    _setStatus(I18n.T("status.anim_ended_frozen"), false);
                else _setStatus(I18n.T("status.anim_ended_freeze_failed"), true);
            }
            else if(_anim.Ended && _animationSpeed.Frozen && _animationSpeed.OwnsCurrentValue())
                _anim.FreezeAtEnd();
        }

        // fps only follows the Vivacity timeline; the animation bar is in seconds and has no fps of its own
        if(Source == PlaybackSource.Vivacity && SyncFps && _brio.IsConnected)
        {
            if(_brio.TimelineFps != _tl.Fps)
            {
                try { AlignToVivacity(); }
                catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or OverflowException)
                {
                    SyncFps = false;
                    _setStatus(I18n.T("status.vivacity_fps_sync_paused", ex.Message), true);
                }
            }
        }

        // Publish an imported length before polling the previous source length.
        SyncImportedVivacityLength();
        if(SyncLength && SourceAvailable) SyncLengthFromSource();

    }

    public void UpdatePlayhead(bool xatBound)
    {
        if(SourceAvailable && (FollowingSource || _transportOwned || xatBound))
            _tl.Playhead = (float)Math.Clamp(SourceFrame, 0, _tl.Length);
    }

    public void ImportedProject()
    {
        _importedVivacityPending = Source == PlaybackSource.Vivacity && SyncLength;
        SyncImportedVivacityLength();
        _clockEpoch++;
    }

    public void RestoredProject(int previousLength)
    {
        _importedVivacityPending = false;
        if(LengthFromVivacity && previousLength != _tl.Length) WriteVivacityLength(_tl.Length);
    }

    public void ResetClock()
    {
        ReleaseAnimFreeze();
        _anim.Reset();
        _lastAnimationIdentity = default;
        _lastBaseOverride = null;
        _transportOwned = false;
        _clockEpoch++;
    }
}
