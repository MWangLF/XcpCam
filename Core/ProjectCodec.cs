using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace XcpCam.Core;

/// <summary>Versioned UTF-8 project payload. Only the listed model members belong to the wire format.</summary>
public static class ProjectCodec
{
    private const int MaxBytes = 32 * 1024 * 1024;
    private const int MaxCollection = 200_000;
    private const int MaxDepth = 64;
    private const int CurrentVersion = 2;

    private sealed record ProjectEnvelope(int Version, int Fps, int Length, float Playhead, int ActiveTrackIndex,
        int PathInfluence, Guid[] SelectedNodes, List<CamTrack> Tracks, List<CurveObject> Curves)
    {
        public static ProjectEnvelope From(CamTimeline.ProjectState state) => new(CurrentVersion, state.Fps, state.Length,
            state.Playhead, state.ActiveTrackIndex, state.PathInfluence, state.SelectedNodes, state.Tracks, state.Curves);

        public CamTimeline.ProjectState ToState() => new(Fps, Length, Playhead, ActiveTrackIndex, PathInfluence, SelectedNodes, Tracks, Curves);
    }

    private static readonly Dictionary<Type, string> Members = new()
    {
        [typeof(ProjectEnvelope)] = "Version Fps Length Playhead ActiveTrackIndex PathInfluence SelectedNodes Tracks Curves",
        [typeof(CamTrack)] = "Name Color Muted Solo Keys Shots FollowPath TrackConstraints Space NodePathInterpolation",
        [typeof(CameraSpace)] = "Mode TargetName TargetIndex FollowRotation",
        [typeof(Keyframe)] = "Id Frame HoldFrames CutIn CutAuto LastGap TimeSec Pos Rot Fov Tangent HoldSec SelfCheckError TargetName BasePos BaseRot",
        [typeof(ShotCurves)] = "Id AnchorNodeId Start End Name Intervals CutRestore CutObserved SeededNodes HoldRegions nodes poses Space PathProgress Offset followCurve EditorMode simpleVisited neutralSimple parameterSimple ManualFactors",
        [typeof(MotionInterval)] = "Id StartNodeId EndNodeId Start End HoldFrames Linked AutoTiming AutoSnapshot ProjectChannels Ranges FollowDistance SplitTiming SplitCurves SplitHoldFrames",
        [typeof(TimingSlice)] = "Source FrameStart FrameEnd ValueStart ValueSpan",
        [typeof(TimingSource)] = "Start End HoldFrames Curve",
        [typeof(MotionInterval.ChannelTable)] = "Curves Indices",
        [typeof(SpatialCurves)] = "Channels Start End Revision Anchors LegacyInitialized GeneratedRevision DirtyTangents PreserveIntermediateKeys",
        [typeof(FCurve)] = "Keys",
        [typeof(CurveKey)] = "Id NodeId Frame Subframe Value Interpolation Mode AutomaticTangent Left Right",
        [typeof(CurveObject)] = "Id Name Location Rotation Scale Splines OwnerTrack Revision Space",
        [typeof(Spline)] = "Type Cyclic Resolution Order Endpoint Points",
        [typeof(CurvePoint)] = "Id Co Left Right LeftType RightType W Tilt Radius",
        [typeof(FollowPathConstraint)] = "CurveId Enabled FollowCurve Forward Up UseRadius TimeAnchors EditorTiming LoopEndFrame",
        [typeof(TrackConstraint)] = "Id Type Enabled Influence TargetName TargetIndex Bone TargetOffset ScreenOffset TrackAxis UpAxis LockAxis KeepFraming Recorded RecordedFor",
        [typeof(XcpFrame)] = "Pos Rot Fov",
        [typeof(Vector2)] = "X Y", [typeof(Vector3)] = "X Y Z", [typeof(Quaternion)] = "X Y Z W",
        [typeof((double, double))] = "Item1 Item2", [typeof((int, int))] = "Item1 Item2",
    };

    private static readonly JsonSerializerOptions Options = CreateOptions();
    private static JsonSerializerOptions CreateOptions(Dictionary<MotionInterval, LegacySplit>? legacy = null)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if(info.Kind != JsonTypeInfoKind.Object) return;
            var existing = info.Properties.ToDictionary(p => p.Name);
            info.Properties.Clear();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach(string name in Members[info.Type].Split(' '))
            {
                if(legacy != null && info.Type == typeof(MotionInterval) && name.StartsWith("Split", StringComparison.Ordinal)) continue;
                if(!existing.TryGetValue(name, out var member))
                {
                    if(info.Type.GetField(name, flags) is { } field)
                    {
                        member = info.CreateJsonPropertyInfo(field.FieldType, name);
                        member.Get = field.GetValue; member.Set = field.SetValue;
                    }
                    else
                    {
                        var prop = info.Type.GetProperty(name, flags)!;
                        member = info.CreateJsonPropertyInfo(prop.PropertyType, name);
                        member.Get = prop.GetValue; member.Set = prop.SetValue;
                    }
                }
                else if(member.Set == null && info.Type.GetProperty(name, flags) is { CanWrite: true } property)
                    member.Set = property.SetValue;
                member.IsRequired = name is not ("Subframe" or "PreserveIntermediateKeys") &&
                    !(name == "Space" && (info.Type == typeof(CamTrack) || info.Type == typeof(CurveObject))) &&
                    !(name == "NodePathInterpolation" && info.Type == typeof(CamTrack));
                info.Properties.Add(member);
            }
            if(legacy != null && info.Type == typeof(MotionInterval)) AddLegacyProperties(info, legacy);
        });
        return new JsonSerializerOptions
        {
            TypeInfoResolver = resolver, IncludeFields = true, MaxDepth = MaxDepth,
            AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false), new FiniteFloat(), new FiniteDouble() },
        };
    }

    private sealed class FiniteFloat : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
        { float v = r.GetSingle(); Require(float.IsFinite(v), "core.codec.float_overflow"); return v; }
        public override void Write(Utf8JsonWriter w, float v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }
    private sealed class FiniteDouble : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
        { double v = r.GetDouble(); Require(double.IsFinite(v), "core.codec.float_overflow"); return v; }
        public override void Write(Utf8JsonWriter w, double v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }

    public static byte[] Encode(CamTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return Guard(() =>
        {
            var state = timeline.Capture(false);
            ProjectValidation.Validate(state);
            using var stream = new PayloadStream();
            JsonSerializer.Serialize(stream, ProjectEnvelope.From(state), Options);
            var bytes = stream.ToArray();
            CheckSize(bytes);
            return bytes;
        });
    }

    public static CamTimeline Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return Guard(() =>
        {
            CheckSize(bytes);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            Require(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Version", out var property)
                && property.ValueKind == JsonValueKind.Number, "core.codec.unsupported_version");
            int version = root.GetProperty("Version").GetInt32();
            Require(version is 1 or CurrentVersion, "core.codec.unsupported_version");
            Dictionary<MotionInterval, LegacySplit>? legacy = version == 1 ? new() : null;
            var envelope = JsonSerializer.Deserialize<ProjectEnvelope>(bytes, legacy == null ? Options : CreateOptions(legacy));
            if(envelope == null) throw new InvalidDataException(I18n.T("core.codec.empty"));
            var state = envelope.ToState();
            if(legacy != null) MigrateLegacyTiming(state, legacy);
            ProjectValidation.Validate(state);
            var timeline = new CamTimeline();
            timeline.Restore(state, true);
            return timeline;
        });
    }

    private sealed class PayloadStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Require(Length + count <= MaxBytes, "core.codec.too_large");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Require(Length + buffer.Length <= MaxBytes, "core.codec.too_large");
            base.Write(buffer);
        }
    }

    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch(Exception ex) when(ex is JsonException or ArgumentException or NullReferenceException or OverflowException or FormatException)
        { throw new InvalidDataException(I18n.T("core.codec.invalid"), ex); }
        catch(TargetInvocationException ex) when(ex.InnerException is InvalidDataException error)
        { throw new InvalidDataException(error.Message, error); }
    }

    private static void Require(bool ok, string reasonKey)
    { if(!ok) throw new InvalidDataException(I18n.T(reasonKey)); }

    // Bound token and container counts before constructing a model (even tiny {} entries allocate objects).
    private static void CheckSize(byte[] bytes)
    {
        Require(bytes.Length is > 0 and <= MaxBytes, "core.codec.invalid_len");
        var r = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxDepth });
        Span<int> counts = stackalloc int[MaxDepth + 1]; counts.Clear();
        int tokens = 0;
        while(r.Read())
        {
            Require(++tokens <= 4_000_000, "core.codec.too_many_tokens");
            if(r.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject) continue;
            Require(++counts[r.CurrentDepth] <= MaxCollection * 2, "core.codec.collection_too_large");
            if(r.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject) counts[r.CurrentDepth + 1] = 0;
            Require(r.ValueSpan.Length <= 1_048_576, "core.codec.field_too_long");
        }
    }

    // V1 kept whole intervals inside their descendants. Read the original shape into a local
    // side table so runtime intervals and V2 snapshots never retain a recursive object graph.
    private sealed class LegacySplit
    {
        public MotionInterval? Parent;
        public Dictionary<CameraChannel, FCurve>? Curves;
        public Dictionary<CameraChannel, (double start, double end)>? Values;
        public int HoldFrames;
        public double TimeStart, TimeEnd;
    }

    private static void AddLegacyProperties(JsonTypeInfo info, Dictionary<MotionInterval, LegacySplit> entries)
    {
        void Add<T>(string name, Action<LegacySplit, T> set)
        {
            var property = info.CreateJsonPropertyInfo(typeof(T), name);
            property.Get = _ => default(T);
            property.Set = (obj, value) =>
            {
                var interval = (MotionInterval)obj;
                if(!entries.TryGetValue(interval, out var split)) entries.Add(interval, split = new());
                set(split, (T)value!);
            };
            property.IsRequired = true;
            info.Properties.Add(property);
        }
        Add<MotionInterval?>("splitTiming", (s, v) => s.Parent = v);
        Add<Dictionary<CameraChannel, FCurve>?>("splitCurves", (s, v) => s.Curves = v);
        Add<Dictionary<CameraChannel, (double start, double end)>?>("splitValues", (s, v) => s.Values = v);
        Add<int>("splitHoldFrames", (s, v) => s.HoldFrames = v);
        Add<double>("splitTimeStart", (s, v) => s.TimeStart = v);
        Add<double>("splitTimeEnd", (s, v) => s.TimeEnd = v);
    }

    private static void MigrateLegacyTiming(CamTimeline.ProjectState state, Dictionary<MotionInterval, LegacySplit> entries)
    {
        foreach(var track in state.Tracks)
            foreach(var shot in track.Shots)
                foreach(var interval in shot.Intervals) Migrate(interval);

        void Migrate(MotionInterval interval)
        {
            var split = entries[interval];
            ProjectValidation.ValidateInterval(interval);
            if(split.Parent is not { } parent) return;
            Require(split.Curves != null && split.Values != null, "core.codec.incomplete_split");
            ProjectValidation.ValidateProgressTable(split.Curves!);
            ProjectValidation.Complete(split.Values!);
            Require(split.TimeStart >= parent.Start && split.TimeEnd <= parent.End && split.TimeStart <= split.TimeEnd,
                "core.codec.invalid_interval");
            Migrate(parent);
            var source = parent.FreezeTiming();
            var timing = new Dictionary<CameraChannel, TimingSlice>();
            foreach(var (channel, range) in split.Values!)
            {
                Require(range.start >= 0 && range.end <= 1 && range.start <= range.end, "core.codec.invalid_interval");
                timing.Add(channel, source[channel].Slice(parent.FractionAt(split.TimeStart), parent.FractionAt(split.TimeEnd), range.start, range.end));
            }
            interval.SplitTiming = timing;
            interval.SplitCurves = split.Curves;
            interval.SplitHoldFrames = split.HoldFrames;
        }
    }
}
