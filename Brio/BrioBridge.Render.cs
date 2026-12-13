using System;
using System.Numerics;
using XcpCam.Core;

namespace XcpCam.BrioInterop;

public sealed partial class BrioBridge
{
    internal sealed class RenderLease : IDisposable
    {
        private readonly BrioBridge _bridge;
        private readonly object _timeline, _camera, _time, _projection, _settings;
        private readonly bool _oldEnableFov;
        private readonly Vector3 _position, _rotation;
        private readonly float _roll, _fov;
        private readonly double _originalFrame, _rate;
        private readonly long _initialTime;
        private readonly bool _wasPlaying, _vivacity, _advanceTime;
        private long _lastTime;
        private double _lastFrame;
        private bool _started;

        private static InvalidOperationException Changed() => new(I18n.T("render.changed"));
        private static T Require<T>(object obj, string name) => Get(obj, name) is T value ? value : throw new MissingMemberException(obj.GetType().Name, name);

        public RenderLease(BrioBridge bridge, bool vivacity, double lastSecond)
        {
            _bridge = bridge;
            _vivacity = vivacity;
            if(!bridge.IsCurrentSession || !bridge.CurrentCameraIsFree || bridge.LiveCutscene?.IsRunning != false)
                throw new InvalidOperationException(I18n.T("render.require"));
            var cutscene = GetService(bridge._asm!, bridge._tCutscene) ?? throw Changed();
            _projection = Get(cutscene, "VirtualCamera") ?? throw Changed();
            _settings = Get(cutscene, "CameraSettings") ?? throw Changed();
            if(ReadBool(_projection, "IsActiveCamera")) throw Changed();
            _oldEnableFov = ReadBool(_settings, "EnableFOV");
            _timeline = bridge._timeline ?? throw Changed();
            _camera = Get(bridge._vcm, "CurrentCamera") ?? throw Changed();
            _position = Require<Vector3>(_camera, "Position");
            _rotation = Require<Vector3>(_camera, "Rotation");
            _roll = Require<float>(_camera, "PivotRotation");
            _fov = Require<float>(_camera, "FoV");
            _originalFrame = _lastFrame = Require<double>(_timeline, "_currentTime");
            _rate = bridge.TimelineRate;
            _wasPlaying = ReadBool(_timeline, "IsPlaying");
            if(vivacity && (!bridge.Has("TimelineService.ApplyCurrentFrame", "TimelineService.FrameMax", "TimelineService.FrameMin")
                || bridge.FrameMin > 0 || lastSecond * _rate > bridge.FrameMax + 1e-6))
                throw new InvalidOperationException(I18n.T("render.range"));
            _time = GetService(bridge._asm!, bridge._asm!.GetType("Brio.Game.World.TimeService")) ?? throw Changed();
            _advanceTime = !ReadBool(_time, "IsTimeFrozen");
            _initialTime = _lastTime = Require<long>(_time, "EorzeaTime");
        }

        public void Start()
        {
            _started = true;
            if(_advanceTime) Set(_time, "IsTimeFrozen", true, true);
            _bridge.SetTimelinePlaying(false);
            // Brio uses the free camera for view and its separate projection override for absolute FoV.
            // Do not start playback or change the user's XAT file.
            Set(_settings, "EnableFOV", true, true);
            Set(_projection, "IsActiveCamera", true, true);
            Check();
        }

        private bool Live => _bridge.IsCurrentSession && ReferenceEquals(_timeline, _bridge._timeline);
        private bool SameCamera => ReferenceEquals(_camera, Get(_bridge._vcm, "CurrentCamera")) && _bridge.CurrentCameraIsFree;
        private bool OwnsFrame => !_bridge.TimelineIsPlaying && Math.Abs(_bridge.TimelineTime - _lastFrame) < 1e-6;

        public void Check()
        {
            if(!Live || !SameCamera || !OwnsFrame || _bridge.LiveCutscene?.IsRunning != false ||
                !ReadBool(_projection, "IsActiveCamera") || !ReadBool(_settings, "EnableFOV") ||
                !ReadBool(_time, "IsTimeFrozen") || Require<long>(_time, "EorzeaTime") != _lastTime ||
                (_vivacity && _bridge.TimelineRate != _rate)) throw Changed();
        }

        public void Apply(double seconds)
        {
            // One Eorzean day is 4,200 real seconds. Respect an already frozen set.
            if(_advanceTime)
            {
                long time = _initialTime + (long)Math.Floor(seconds * 144 / 7);
                if(time != _lastTime) Set(_time, "EorzeaTime", _lastTime = time, true);
            }
            if(!_vivacity) return;
            _lastFrame = seconds * _rate;
            _bridge.SetTimelineTime(_lastFrame);
            Check();
        }

        public void Dispose()
        {
            if(!_started || !Live) return;
            _started = false;
            // A failed restore in one Brio service must not leave the other services locked.
            Exception? failure = null;
            void Restore(Action action)
            {
                try { action(); }
                catch(Exception ex) { failure ??= ex; }
            }
            Restore(() =>
            {
                if(_bridge.LiveCutscene?.IsRunning != false) return;
                Set(_projection, "IsActiveCamera", false, true);
                if(!_oldEnableFov) Set(_settings, "EnableFOV", false, true);
            });
            Restore(() =>
            {
                if(!_advanceTime || !ReadBool(_time, "IsTimeFrozen")) return;
                try { if(Require<long>(_time, "EorzeaTime") == _lastTime) Set(_time, "EorzeaTime", _initialTime, true); }
                finally { Set(_time, "IsTimeFrozen", false, true); }
            });
            Restore(() =>
            {
                if(!OwnsFrame || _bridge.LiveCutscene?.IsRunning != false) return;
                if(_vivacity && SameCamera) _bridge.SetTimelineTime(_originalFrame);
                if(_wasPlaying) _bridge.SetTimelinePlaying(true);
            });
            Restore(() =>
            {
                if(!SameCamera || _bridge.LiveCutscene?.IsRunning != false) return;
                Set(_camera, "FoV", _fov, true);
                Set(_camera, "Position", _position, true);
                Set(_camera, "Rotation", _rotation, true);
                Set(_camera, "PivotRotation", _roll, true);
            });
            if(failure != null) throw new InvalidOperationException(failure.Message, failure);
        }
    }
}
