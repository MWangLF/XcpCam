using System;
using System.Collections.Generic;
using XcpCam.Application;
using XcpCam.BrioInterop;
using XcpCam.Core;

namespace XcpCam;

/// <summary>Drive only the explicitly bound animation. Other actors advance through the engine's simulation.</summary>
internal sealed class RenderActors : IDisposable
{
    private readonly List<(AnimationClock Clock, AnimationSample Sample)> _observed = [];
    private readonly AnimationClock? _bound;
    private readonly AnimationSpeedLease _speed;
    private readonly float _original;
    private float _requested;

    public RenderActors(BoneSource bones, BrioBridge brio, EditorPlayback? animation, double lastSecond)
    {
        _speed = new AnimationSpeedLease(brio);
        if(animation != null)
        {
            _bound = new AnimationClock(animation.ResolveAnimationActor);
            _bound.Update(0, false, false);
            if(!_bound.Available || lastSecond > _bound.Duration + 1e-6) throw new InvalidOperationException(I18n.T("render.range"));
            _original = _requested = _bound.Time;
        }
        foreach(var (index, name) in bones.Characters())
        {
            int slot = index;
            var clock = new AnimationClock(() => bones.Resolve(name, ref slot));
            if(clock.TryObserve(out var sample)) _observed.Add((clock, sample));
        }
    }

    public void Start()
    {
        if(_bound != null && !_speed.Pause(_bound.Sample.Identity.Actor))
            throw new InvalidOperationException(I18n.T("status.anim_pause_failed"));
    }

    public void Apply(double seconds)
    {
        if(_bound != null && (!_speed.OwnsCurrentValue() || !_bound.Seek(_requested = (float)seconds)))
            throw new InvalidOperationException(I18n.T("status.anim_seek_failed"));
    }

    public void Observe(bool held)
    {
        if(_bound != null && (!_speed.OwnsCurrentValue() || !_bound.TryObserve(out var now) ||
            now.Identity != _bound.Sample.Identity || Math.Abs(now.Time - _requested) > 0.0001))
            throw new InvalidOperationException(I18n.T("render.changed"));
        for(int i = 0; i < _observed.Count; i++)
        {
            var (clock, last) = _observed[i];
            // Blending can promote a different control to slot 0 after a simulation step.
            // Compare elapsed time only within the same clip, but never accept a replaced actor.
            if(!clock.TryObserve(out var sample) || sample.Identity.Actor != last.Identity.Actor ||
                sample.Identity.ActorId != last.Identity.ActorId ||
                (held && last.Identity == sample.Identity && Math.Abs(last.Time - sample.Time) > 0.0001))
                throw new InvalidOperationException(I18n.T("render.actors") + $" [{i}] {last.Time:F6} → {sample.Time:F6}");
            _observed[i] = (clock, sample);
        }
    }

    public void Dispose()
    {
        try
        {
            if(_bound != null && _speed.OwnsCurrentValue() && _bound.TryObserve(out var now) &&
                now.Identity == _bound.Sample.Identity && Math.Abs(now.Time - _requested) <= 0.0001) _bound.Seek(_original);
        }
        finally { _speed.Release(); }
    }
}
