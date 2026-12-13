using Dalamud.Plugin.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using XcpCam.Core;

namespace XcpCam.BrioInterop;

/// <summary>
/// Reflection bridge to Brio internals (Brio exposes no IPC for its timeline, cameras or XAT player).
/// All member names live here so a Brio update only needs fixes in one place. Every call must run on the
/// framework thread. Resolution is retried periodically; missing members disable the features using them.
/// Verified against Brio 0.8.0.12.
/// </summary>
public sealed partial class BrioBridge
{
    private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly IPluginLog _log;
    private Assembly? _asm;
    private IServiceProvider? _services;
    private DateTime _nextResolve = DateTime.MinValue;

    private Func<string> _status = () => I18n.T("brio.bridge.disconnected");
    public string Status => _status();
    public string? Version { get; private set; }
    public bool IsConnected => _timeline != null;
    public List<string> Missing { get; } = [];

    // services
    private object? _timeline, _config, _vcm;
    private CutscenePlayer? _cutscenePlayer;

    // types
    private Type? _tTimelineSvc, _tCutscene, _tXatFile, _tCamTimelineCap, _tTrack, _tCamKeyframe, _tCamComponents, _tInterp, _tCameraEntity, _tEntity, _tVirtualCamera;

    public bool CanSync => _cutscenePlayer != null && _tXatFile != null
        && Has("CutsceneManager.CameraPath", "CutsceneManager.StartPlayback", "CutsceneManager.StopPlayback",
            "CutsceneManager.IsRunning", "CutsceneManager.CameraSettings", "CutsceneCameraSettings.Loop", "CutsceneCameraSettings.EnableFOV");

    public bool CanBake => _timeline != null && _vcm != null && _tCamKeyframe != null && _tCamComponents != null && _tInterp != null
        && Has("TimelineService.ActiveHosts", "TimelineService.FrameMax", "TimelineService.AddToTimeline",
            "TimelineService.RemoveFromTimeline", "TimelineService.ApplyCurrentFrame", "CameraTimelineCapability._track",
            "TimelineTrack.Keyframes", "TimelineTrack.AddCameraKeyframe", "VirtualCameraManager.GetAllCameras",
            "Entity.Capabilities", "CameraEntity.VirtualCamera", "VirtualCamera.FreeCamValues", "FreeCamValues.DelimitAngle");

    private readonly HashSet<string> _found = [];
    private bool Has(params string[] names) => names.All(_found.Contains);

    public BrioBridge(IPluginLog log) { _log = log; }

    /// <summary>Call every framework tick; cheap when already connected.</summary>
    public void Tick()
    {
        if(DateTime.UtcNow < _nextResolve) return;
        _nextResolve = DateTime.UtcNow.AddSeconds(IsConnected ? 10 : 3);

        try
        {
            foreach(var asm in AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name == "Brio")
                .OrderByDescending(a => a.GetName().Version))
            {
                var services = GetLiveServices(asm);
                if(services == null) continue;
                if(!ReferenceEquals(asm, _asm) || !ReferenceEquals(services, _services) || _timeline == null)
                    Resolve(asm, services);
                return;
            }
            Reset(() => I18n.T("brio.bridge.not_found"));
        }
        catch(Exception ex)
        {
            var msg = ex.Message;
            Reset(() => I18n.T("brio.bridge.connect_failed", msg));
            _log.Warning(ex, "BrioBridge resolve failed");
        }
    }

    private void Reset(Func<string> status)
    {
        _asm = null;
        _services = null;
        _timeline = _config = _vcm = null;
        _cutscenePlayer = null;
        _status = status; Version = null;
    }

    private static IServiceProvider? GetServices(Assembly a)
    {
        var brio = a.GetType("Brio.Brio");
        return brio?.GetField("_services", Stat)?.GetValue(null) as IServiceProvider;
    }

    private static object? GetService(Assembly a, Type? t) => t == null ? null : GetServices(a)?.GetService(t);

    private static IServiceProvider? GetLiveServices(Assembly assembly)
    {
        var services = GetServices(assembly);
        try
        {
            // Brio disposes its provider on unload without clearing the static _services field.
            return services?.GetService(typeof(IServiceProvider)) != null ? services : null;
        }
        catch(ObjectDisposedException) { return null; }
    }

    private bool IsCurrentSession => _asm != null && _services != null && ReferenceEquals(GetLiveServices(_asm), _services);

    private void Resolve(Assembly asm, IServiceProvider services)
    {
        _asm = asm;
        _services = services;
        Missing.Clear();
        _found.Clear();
        Version = asm.GetName().Version?.ToString();

        T? Need<T>(T? v, string name) where T : class
        {
            if(v == null) Missing.Add(name); else _found.Add(name);
            return v;
        }

        _tTimelineSvc = Need(asm.GetType("Brio.Services.Timeline.TimelineService"), "TimelineService");
        _tCutscene = Need(asm.GetType("Brio.Game.Cutscene.CutsceneManager"), "CutsceneManager");
        _tXatFile = Need(asm.GetType("Brio.Files.XATCameraFile"), "XATCameraFile");
        _tCamTimelineCap = Need(asm.GetType("Brio.Capabilities.Timeline.CameraTimelineCapability"), "CameraTimelineCapability");
        _tTrack = Need(asm.GetType("Brio.Services.Timeline.TimelineTrack"), "TimelineTrack");
        _tCamKeyframe = Need(asm.GetType("Brio.Services.Timeline.CameraKeyframe"), "Timeline.CameraKeyframe");
        _tCamComponents = Need(asm.GetType("Brio.Services.Timeline.CameraComponents"), "CameraComponents");
        _tInterp = Need(asm.GetType("Brio.Services.Timeline.InterpolationMode"), "InterpolationMode");
        _tCameraEntity = Need(asm.GetType("Brio.Entities.Camera.CameraEntity"), "CameraEntity");
        _tEntity = Need(asm.GetType("Brio.Entities.Core.Entity"), "Entity");
        _tVirtualCamera = Need(asm.GetType("Brio.Game.Camera.VirtualCamera"), "VirtualCamera");
        var tConfigSvc = asm.GetType("Brio.Config.ConfigurationService");
        var tVcm = asm.GetType("Brio.Game.Camera.VirtualCameraManager");
        var tFreeCamValues = asm.GetType("Brio.Game.Camera.FreeCamValues");
        var tCutsceneSettings = asm.GetType("Brio.Game.Cutscene.CutsceneCameraSettings");

        object? Service(Type? type) => type == null ? null : services.GetService(type);
        _timeline = Need(Service(_tTimelineSvc), "service:TimelineService");
        var cutscene = Need(Service(_tCutscene), "service:CutsceneManager");
        _cutscenePlayer = cutscene == null ? null : new CutscenePlayer(cutscene);
        _config = Need(Service(tConfigSvc), "service:ConfigurationService");
        _vcm = Need(Service(tVcm), "service:VirtualCameraManager");

        void Member(Type? t, string member, string label, BindingFlags flags = Inst)
        {
            bool ok = t != null && (t.GetMember(member, flags).Length > 0);
            if(ok) _found.Add(label); else Missing.Add(label);
        }
        Member(_tTimelineSvc, "IsPlaying", "TimelineService.IsPlaying");
        Member(_tTimelineSvc, "_currentTime", "TimelineService._currentTime");
        Member(_tTimelineSvc, "FrameMin", "TimelineService.FrameMin");
        Member(_tTimelineSvc, "FrameMax", "TimelineService.FrameMax");
        Member(_tTimelineSvc, "ActiveHosts", "TimelineService.ActiveHosts");
        Member(_tTimelineSvc, "AddToTimeline", "TimelineService.AddToTimeline");
        Member(_tTimelineSvc, "RemoveFromTimeline", "TimelineService.RemoveFromTimeline");
        Member(_tTimelineSvc, "ApplyCurrentFrame", "TimelineService.ApplyCurrentFrame");
        Member(_tCutscene, "CameraPath", "CutsceneManager.CameraPath");
        Member(_tCutscene, "StartPlayback", "CutsceneManager.StartPlayback");
        Member(_tCutscene, "StopPlayback", "CutsceneManager.StopPlayback");
        Member(_tCutscene, "IsRunning", "CutsceneManager.IsRunning");
        Member(_tCutscene, "CameraSettings", "CutsceneManager.CameraSettings");
        Member(tCutsceneSettings, "Loop", "CutsceneCameraSettings.Loop");
        Member(tCutsceneSettings, "EnableFOV", "CutsceneCameraSettings.EnableFOV");
        Member(_tCamTimelineCap, "_track", "CameraTimelineCapability._track");
        Member(_tTrack, "AddCameraKeyframe", "TimelineTrack.AddCameraKeyframe");
        Member(_tTrack, "Keyframes", "TimelineTrack.Keyframes");
        Member(_tEntity, "Capabilities", "Entity.Capabilities");
        Member(_tCameraEntity, "VirtualCamera", "CameraEntity.VirtualCamera");
        Member(_tCameraEntity, "CameraType", "CameraEntity.CameraType");
        Member(_tVirtualCamera, "FreeCamValues", "VirtualCamera.FreeCamValues");
        Member(tFreeCamValues, "DelimitAngle", "FreeCamValues.DelimitAngle");
        Member(tVcm, "GetAllCameras", "VirtualCameraManager.GetAllCameras");

        var ver = Version;
        bool connected = IsConnected;
        _status = connected ? () => I18n.T("brio.bridge.connected", ver) : () => I18n.T("brio.bridge.no_timeline_svc");
        _log.Info($"BrioBridge: {Status}; missing=[{string.Join(", ", Missing)}]");
    }

    // ---------------- generic helpers ----------------

    private static object? Get(object? o, string name)
    {
        if(o == null) return null;
        var t = o.GetType();
        var p = t.GetProperty(name, Inst);
        if(p != null) return p.GetValue(o);
        return t.GetField(name, Inst)?.GetValue(o);
    }

    private static void Set(object o, string name, object? value, bool required = false)
    {
        var t = o.GetType();
        var p = t.GetProperty(name, Inst);
        if(p != null && p.CanWrite) { p.SetValue(o, value); return; }
        var f = t.GetField(name, Inst) ?? t.GetField($"<{name}>k__BackingField", Inst);
        if(f != null) { f.SetValue(o, value); return; }
        if(required) throw new MissingMemberException(t.FullName, name);
    }

    private static object? CallRequired(object o, string name, params object?[] args)
    {
        var t = o.GetType();
        var method = t.GetMethod(name, Inst) ?? throw new MissingMethodException(t.FullName, name);
        return method.Invoke(o, args);
    }

    private static bool ReadBool(object o, string name) => Get(o, name) is bool value
        ? value : throw new MissingMemberException(o.GetType().FullName, name);

    private static object? Call(object? o, string name, params object?[] args)
    {
        if(o == null) return null;
        var m = o.GetType().GetMethods(Inst).FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
        return m?.Invoke(o, args);
    }

    // ---------------- timeline ----------------

    public bool TimelineIsPlaying => Get(_timeline, "IsPlaying") is true;
    public double TimelineTime => Get(_timeline, "_currentTime") is double d ? d : 0;
    public int FrameMin => Get(_timeline, "FrameMin") is int i ? i : 0;
    public int FrameMax
    {
        get => Get(_timeline, "FrameMax") is int i ? i : 100;
        set { if(_timeline != null) Set(_timeline, "FrameMax", value); }
    }

    public double TimelineRate
    {
        get
        {
            var cfg = Get(Get(_config, "Configuration"), "Timeline");
            return Core.TransportMath.ValidFps(Get(cfg, "PlaybackFramesPerSecond"));
        }
    }

    // The editor uses integer frames/rates; timing conversions use TimelineRate, without rounding.
    public int TimelineFps => (int)Math.Round(TimelineRate);

    public bool TimelineLoop
    {
        get => Get(Get(Get(_config, "Configuration"), "Timeline"), "Loop") is true;
        set
        {
            var cfg = Get(Get(_config, "Configuration"), "Timeline")
                ?? throw new InvalidOperationException(I18n.T("brio.bridge.loop_unavailable"));
            Set(cfg, "Loop", value);
        }
    }

    public void StopTimeline()
    {
        if(_timeline == null) throw new InvalidOperationException(I18n.T("brio.bridge.timeline_disconnected"));
        Call(_timeline, "Stop");
    }

    /// <summary>
    /// Freezes / unfreezes the GPose target's animation through Brio's ActionTimelineCapability so Brio's own
    /// speed hook keeps it at that speed (needed when we scrub the animation ourselves).
    /// </summary>
    public bool SetTargetAnimationFrozen(nint gameObjectAddress, bool frozen)
        => SetTargetAnimationSpeed(gameObjectAddress, frozen ? 0f : null);

    /// <summary>
    /// Sets the GPose target's overall animation speed through Brio (same as Brio's speed / freeze controls).
    /// <paramref name="speed"/> null = remove the override (back to the game's own speed).
    /// </summary>
    public bool SetTargetAnimationSpeed(nint gameObjectAddress, float? speed)
    {
        if(_asm == null) return false;
        var em = GetService(_asm, _asm.GetType("Brio.Entities.EntityManager"));
        var tCap = _asm.GetType("Brio.Capabilities.Actor.ActionTimelineCapability");
        if(em == null || tCap == null) return false;
        if(Call(em, "TryGetAllActors") is not IEnumerable actors) return false;

        foreach(var actor in actors)
        {
            if(Get(actor, "GameObject") is not Dalamud.Game.ClientState.Objects.Types.IGameObject go || go.Address != gameObjectAddress)
                continue;
            if(Get(actor, "Capabilities") is not IEnumerable caps) return false;
            var cap = caps.Cast<object>().FirstOrDefault(c => tCap.IsInstanceOfType(c));
            if(cap == null) return false;
            if(speed is float s) Call(cap, "SetOverallSpeedOverride", s);
            else Call(cap, "ResetOverallSpeedOverride");
            return true;
        }
        return false;
    }

    /// <summary>Actor-specific handle; validated against Brio's live actor/capability list before every access.</summary>
    public sealed record AnimationActor(object Entity, object Capability, nint Address, ulong GameObjectId);

    public AnimationActor? GetAnimationActor(nint address)
    {
        if(_asm == null) return null;
        var em = GetService(_asm, _asm.GetType("Brio.Entities.EntityManager"));
        var type = _asm.GetType("Brio.Capabilities.Actor.ActionTimelineCapability");
        if(type == null || Call(em, "TryGetAllActors") is not IEnumerable actors) return null;
        foreach(var entity in actors)
        {
            if(Get(entity, "GameObject") is not Dalamud.Game.ClientState.Objects.Types.IGameObject go || go.Address != address) continue;
            if(Get(entity, "Capabilities") is not IEnumerable caps) continue;
            var cap = caps.Cast<object>().FirstOrDefault(type.IsInstanceOfType);
            if(cap != null) return new AnimationActor(entity, cap, go.Address, go.GameObjectId);
        }
        return null;
    }

    public bool TryAnimationSpeed(AnimationActor actor, out float? speedOverride, out float effective)
    {
        speedOverride = null; effective = 0;
        var live = GetAnimationActor(actor.Address);
        if(live == null || !ReferenceEquals(live.Entity, actor.Entity) || !ReferenceEquals(live.Capability, actor.Capability)
            || live.GameObjectId != actor.GameObjectId) return false;
        var raw = Get(live.Capability, "SpeedMultiplierOverride");
        speedOverride = raw is float f ? f : null;
        effective = Convert.ToSingle(Get(live.Capability, "SpeedMultiplier"));
        return float.IsFinite(effective);
    }

    /// <summary>
    /// Whether Brio has an animation applied to the actor (ActionTimelineCapability.HasBaseOverride): set by
    /// "Play" / "Play all Animations", cleared by "Stop" / "Stop all Animations". Null when unreadable.
    /// </summary>
    public bool? HasBaseOverride(AnimationActor actor)
    {
        var live = GetAnimationActor(actor.Address);
        if(live == null || !ReferenceEquals(live.Capability, actor.Capability)) return null;
        return Get(live.Capability, "HasBaseOverride") is bool b ? b : null;
    }

    public bool WriteAnimationSpeed(AnimationActor actor, float? speedOverride, float nativeSpeed)
    {
        if(!TryAnimationSpeed(actor, out _, out _)) return false;
        // ResetOverallSpeedOverride only removes the hook override. First write the native speed too,
        // otherwise a zero written by our Pause may remain in OverallSpeed until the game recalculates it.
        Call(actor.Capability, "SetOverallSpeedOverride", speedOverride ?? nativeSpeed);
        if(speedOverride == null) Call(actor.Capability, "ResetOverallSpeedOverride");
        return true;
    }

    /// <summary>Plays / pauses Brio's Vivacity timeline (TimelineService.TogglePlay only flips the state).</summary>
    public void SetTimelinePlaying(bool playing)
    {
        if(_timeline == null) return;
        if(TimelineIsPlaying != playing) Call(_timeline, "TogglePlay");
    }

    /// <summary>Moves Brio's Vivacity playhead (fractional frames allowed) and applies it to all timeline hosts.</summary>
    public void SetTimelineTime(double frame)
    {
        if(_timeline == null) return;
        _timeline.GetType().GetField("_currentTime", Inst)?.SetValue(_timeline, frame);
        Call(_timeline, "ApplyCurrentFrame", true);
    }

    /// <summary>
    /// Points Brio's current camera at a world pose, if it is a free camera (used to look through a node).
    /// Returns false if the current camera is not a free camera.
    /// </summary>
    public bool SetCurrentFreeCamPose(Vector3 position, float yaw, float pitch, float roll, float? fovOffset)
    {
        var vc = Get(_vcm, "CurrentCamera");
        if(vc == null || Get(vc, "IsFreeCamera") is not true) return false;
        Set(vc, "Position", position);
        Set(vc, "Rotation", new Vector3(yaw, pitch, 0));
        Set(vc, "PivotRotation", roll);
        if(fovOffset is float f) Set(vc, "FoV", f);
        return true;
    }

    // ---------------- XAT cutscene player ----------------

    internal IBrioCutscenePlayer? LiveCutscene => IsConnected && CanSync && IsCurrentSession ? _cutscenePlayer : null;

    /// <summary>Parses an .xcp the same way as Brio's Browse button, before modifying the live player.</summary>
    internal object ReadCutsceneFile(string path)
    {
        if(_tXatFile == null) throw new InvalidOperationException(I18n.T("brio.bridge.xat_unavailable"));
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        return Activator.CreateInstance(_tXatFile, br)!;
    }

    private sealed class CutscenePlayer(object manager) : IBrioCutscenePlayer
    {
        private object Settings => Get(manager, "CameraSettings")
            ?? throw new InvalidOperationException(I18n.T("brio.bridge.xat_unavailable"));

        public object? CameraPath
        {
            get => Get(manager, "CameraPath");
            set => Set(manager, "CameraPath", value, required: true);
        }

        public bool Loop
        {
            get => ReadBool(Settings, "Loop");
            set => Set(Settings, "Loop", value, required: true);
        }

        public bool FovEnabled
        {
            get => ReadBool(Settings, "EnableFOV");
            set => Set(Settings, "EnableFOV", value, required: true);
        }

        public bool IsRunning => ReadBool(manager, "IsRunning");
        public void Start() => CallRequired(manager, "StartPlayback");
        public void Stop() => CallRequired(manager, "StopPlayback");
    }

    /// <summary>True when Brio's current camera is a free camera (XAT playback is suppressed in that case).</summary>
    public bool CurrentCameraIsFree => Get(Get(_vcm, "CurrentCamera"), "IsFreeCamera") is true;

    // ---------------- cameras & timeline camera track ----------------

    public sealed record FreeCam(object Entity, object Capability, string Name, bool InTimeline);

    public List<FreeCam> GetFreeCameras()
    {
        var list = new List<FreeCam>();
        if(_vcm == null || _tCamTimelineCap == null || !IsCurrentSession) return list;

        var active = (Get(_timeline, "ActiveHosts") as IEnumerable)?.Cast<object>().ToList() ?? [];
        if(Call(_vcm, "GetAllCameras") is not IEnumerable cams) return list;

        foreach(var cam in cams)
        {
            if(Get(cam, "Capabilities") is not IEnumerable caps) continue;
            var cap = caps.Cast<object>().FirstOrDefault(c => _tCamTimelineCap.IsInstanceOfType(c));
            if(cap == null) continue;
            var name = Get(cam, "FriendlyName") as string ?? "Camera";
            list.Add(new FreeCam(cam, cap, name, active.Any(host => ReferenceEquals(host, cap))));
        }
        return list;
    }

    internal sealed record CameraBakeTarget(object Timeline, object CameraManager, FreeCam Camera, object Track,
        object VirtualCamera, object Settings);

    internal sealed record CameraBakeSnapshot(CameraBakeTarget Target, IList Keys, int FrameMax, bool DelimitAngle, bool InTimeline);

    private CameraBakeTarget? FindBakeTarget(FreeCam cam)
    {
        if(!CanBake || !IsCurrentSession || _timeline is not { } timeline || _vcm is not { } manager
            || Call(manager, "GetAllCameras") is not IEnumerable cameras
            || !cameras.Cast<object>().Any(entity => ReferenceEquals(entity, cam.Entity))
            || Get(cam.Entity, "Capabilities") is not IEnumerable caps
            || !caps.Cast<object>().Any(cap => ReferenceEquals(cap, cam.Capability))
            || _tCamTimelineCap?.IsInstanceOfType(cam.Capability) != true
            || Get(cam.Capability, "_track") is not { } track
            || Get(cam.Entity, "VirtualCamera") is not { } virtualCamera
            || Get(virtualCamera, "FreeCamValues") is not { } settings)
            return null;

        return new CameraBakeTarget(timeline, manager, cam, track, virtualCamera, settings);
    }

    internal bool IsBakeTargetLive(CameraBakeSnapshot snapshot)
    {
        var target = snapshot.Target;
        var live = FindBakeTarget(target.Camera);
        return live != null && ReferenceEquals(live.Timeline, target.Timeline)
            && ReferenceEquals(live.CameraManager, target.CameraManager) && ReferenceEquals(live.Track, target.Track)
            && ReferenceEquals(live.VirtualCamera, target.VirtualCamera) && ReferenceEquals(live.Settings, target.Settings);
    }

    internal CameraBakeSnapshot CaptureBake(FreeCam cam) => CaptureBake(FindBakeTarget(cam) ?? throw MissingBakeTarget());

    internal CameraBakeSnapshot CaptureBake(CameraBakeSnapshot snapshot) => CaptureBake(RequireLiveTarget(snapshot));

    private CameraBakeTarget RequireLiveTarget(CameraBakeSnapshot snapshot) =>
        IsBakeTargetLive(snapshot) ? snapshot.Target : throw MissingBakeTarget();

    private static InvalidOperationException MissingBakeTarget() => new(I18n.T("brio.bridge.no_cam_track"));

    private static CameraBakeSnapshot CaptureBake(CameraBakeTarget target)
    {
        if(Get(target.Timeline, "FrameMax") is not int frameMax)
            throw new MissingMemberException(target.Timeline.GetType().FullName, "FrameMax");
        return new CameraBakeSnapshot(target, BrioTrackKeys.Copy(TrackKeys(target)), frameMax,
            ReadBool(target.Settings, "DelimitAngle"), InTimeline(target));
    }

    internal void ApplyBake(CameraBakeSnapshot before, IReadOnlyList<FreeCamKey> keys, bool clearExisting, bool enableDelimitAngle)
    {
        var target = RequireLiveTarget(before);
        if(clearExisting) TrackKeys(target).Clear();
        AddCameraKeys(target, keys);
        int lastFrame = keys.Count > 0 ? keys[^1].Frame : 0;
        if(before.FrameMax < lastFrame) Set(target.Timeline, "FrameMax", lastFrame, required: true);
        if(enableDelimitAngle) Set(target.Settings, "DelimitAngle", true, required: true);
        SetTimelineMembership(target, true);
        CallRequired(target.Timeline, "ApplyCurrentFrame", true);
    }

    internal void RestoreBake(CameraBakeSnapshot snapshot)
    {
        var target = RequireLiveTarget(snapshot);
        Set(target.Track, "Keyframes", BrioTrackKeys.Copy(snapshot.Keys), required: true);
        Set(target.Timeline, "FrameMax", snapshot.FrameMax, required: true);
        Set(target.Settings, "DelimitAngle", snapshot.DelimitAngle, required: true);
        SetTimelineMembership(target, snapshot.InTimeline);
        CallRequired(target.Timeline, "ApplyCurrentFrame", true);
    }

    private static IList TrackKeys(CameraBakeTarget target) => Get(target.Track, "Keyframes") as IList ?? throw MissingBakeTarget();

    private static bool InTimeline(CameraBakeTarget target)
    {
        if(Get(target.Timeline, "ActiveHosts") is not IEnumerable hosts)
            throw new MissingMemberException(target.Timeline.GetType().FullName, "ActiveHosts");
        return hosts.Cast<object>().Any(host => ReferenceEquals(host, target.Camera.Capability));
    }

    private static void SetTimelineMembership(CameraBakeTarget target, bool active)
    {
        if(InTimeline(target) == active) return;
        CallRequired(target.Timeline, active ? "AddToTimeline" : "RemoveFromTimeline", target.Camera.Capability);
    }

    /// <param name="Step">Hard cut: Brio holds the previous key's value until this frame, then jumps (InterpolationMode.Step).</param>
    public readonly record struct FreeCamKey(int Frame, Vector3 Position, float Yaw, float Pitch, float Roll, float FovOffset, bool Step = false);

    /// <summary>Writes free-cam keyframes into the camera's timeline track (linear: Bezier with straight handles; Step for cuts).</summary>
    private void AddCameraKeys(CameraBakeTarget target, IReadOnlyList<FreeCamKey> keys)
    {
        var add = _tTrack!.GetMethod("AddCameraKeyframe", Inst) ?? throw new InvalidOperationException(I18n.T("brio.bridge.no_add_keyframe"));
        var all = Enum.Parse(_tCamComponents!, "All");
        var bezier = Enum.Parse(_tInterp!, "Bezier");
        var step = Enum.Parse(_tInterp!, "Step");
        var vc = target.VirtualCamera;

        // keep lens fields Brio does not use for free cams as they currently are
        var angle = Get(vc, "Angle") is Vector2 a ? a : Vector2.Zero;
        var pan = Get(vc, "Pan") is Vector2 p ? p : Vector2.Zero;
        var zoom = Get(vc, "Zoom") is float z ? z : 0f;

        foreach(var k in keys)
        {
            var kf = Activator.CreateInstance(_tCamKeyframe!)!;
            Set(kf, "Position", k.Position, required: true);
            Set(kf, "Rotation", new Vector3(k.Yaw, k.Pitch, 0), required: true);
            Set(kf, "Angle", angle, required: true);
            Set(kf, "Pan", pan, required: true);
            Set(kf, "Zoom", zoom, required: true);
            Set(kf, "FoV", k.FovOffset, required: true);
            Set(kf, "PivotRotation", k.Roll, required: true);

            var mode = k.Step ? step : bezier;
            var tk = add.Invoke(target.Track, [k.Frame, kf, all, mode])
                ?? throw new InvalidOperationException(I18n.T("brio.bridge.no_add_keyframe"));
            // AddCameraKeyframe merges into an existing key without changing its mode.
            Set(tk, "InterpolationMode", mode, required: true);
            // Straight easing handles give linear interpolation between dense samples.
            Set(tk, "P1", new Vector2(1f / 3f, 1f / 3f), required: true);
            Set(tk, "P2", new Vector2(2f / 3f, 2f / 3f), required: true);
        }
    }
}
