using System;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using XcpCam.Core;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace XcpCam;

/// <summary>Framework.Update precedes the native tick. Schedule one tick and check it on the next update.</summary>
internal sealed unsafe class SceneClock : IDisposable
{
    private readonly nint _instance;
    private bool _paused, _disposed;
    private float _scheduled;
    private uint _counter;
    private readonly byte _weather;
    private float _transition;

    public SceneClock()
    {
        var f = Framework.Instance();
        var env = EnvManager.Instance();
        if(f == null || env == null || f->PauseFrameTicksCounter != 0 || f->NextFrameDeltaTimeOverride != 0 || !Available(f))
            throw Conflict();
        _instance = (nint)f;
        _weather = env->ActiveWeather;
        _transition = env->CurrentTransitionTime;
    }

    private static bool Available(Framework* f) => f->FrameDeltaTimeOverride == 0 && f->FrameDeltaFactor is 0 or 1;
    private static InvalidOperationException Conflict() => new(I18n.T("render.clock"));

    public void Schedule(float seconds)
    {
        var f = Framework.Instance();
        if(_disposed || (nint)f != _instance || !Available(f) || f->NextFrameDeltaTimeOverride != 0 ||
            f->PauseFrameTicksCounter != (_paused ? 1 : 0)) throw Conflict();
        _counter = f->FrameCounter;
        _scheduled = seconds;
        // A zero override means real time. Only hold our own pause while waiting for pixels.
        if(_paused != (seconds == 0))
        {
            _paused = seconds == 0;
            f->PauseFrameTicksCounter += _paused ? 1 : -1;
        }
        if(!_paused) f->NextFrameDeltaTimeOverride = seconds;
    }

    public float Observe()
    {
        var f = Framework.Instance();
        if(_disposed || (nint)f != _instance || f->FrameCounter != unchecked(_counter + 1) ||
            f->NextFrameDeltaTimeOverride != 0 || !Available(f)) throw Conflict();
        _scheduled = 0;
        var env = EnvManager.Instance();
        if(env == null || env->ActiveWeather != _weather ||
            (_paused && MathF.Abs(env->CurrentTransitionTime - _transition) > 0.0001f))
            throw new InvalidOperationException(I18n.T("render.weather"));
        _transition = env->CurrentTransitionTime;
        return f->FrameDeltaTime;
    }

    public void Dispose()
    {
        if(_disposed) return;
        _disposed = true;
        var f = Framework.Instance();
        if((nint)f != _instance) return;
        if(_paused && f->PauseFrameTicksCounter > 0) f->PauseFrameTicksCounter--;
        if(_scheduled > 0 && f->NextFrameDeltaTimeOverride == _scheduled) f->NextFrameDeltaTimeOverride = 0;
    }
}
