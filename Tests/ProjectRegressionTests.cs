using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using XcpCam.Core;

namespace XcpCam.Tests;

internal static class ProjectRegressionTests
{
    public static void Run(Action<bool, string> check)
    {
        DeleteTrack(check);
        RejectDuplicateProgressFrame(check);
        RepeatedHeldSplits(check);
        ReadV1Project(check);
    }

    private static Keyframe Node(int frame, int hold = 0) => new()
    {
        Frame = frame, HoldFrames = hold, Pos = new Vector3(frame * .1f, 1, 0),
        Rot = Quaternion.CreateFromYawPitchRoll(frame * .006f, .2f, .1f), Fov = .65f + frame * .001f,
    };

    private static void DeleteTrack(Action<bool, string> check)
    {
        var timeline = new CamTimeline();
        var bottom = timeline.ActiveTrack;
        var survivor = Node(0);
        bottom.Keys.Add(survivor);
        var removed = timeline.AddTrack();
        var victim = Node(10);
        removed.Keys.Add(victim);
        timeline.AddTrack();
        timeline.ActiveTrackIndex = 1;
        timeline.SelectNodes([survivor.Id, victim.Id]);
        timeline.Snapshot();
        long revision = timeline.Revision, selectionRevision = timeline.SelectionRevision;
        timeline.RemoveTrack(1);

        check(ReferenceEquals(timeline.ActiveTrack, bottom) && timeline.Revision > revision && timeline.SelectionRevision > selectionRevision,
            "delete track picks a surviving active track and invalidates derived state");
        check(ProjectCodec.Decode(ProjectCodec.Encode(timeline)).SelectedNodes.SetEquals([survivor.Id]),
            "delete track prunes only its selection before embedded export");
        timeline.Undo();
        check(timeline.Tracks.Count == 3 && timeline.AllKeys.Any(node => node.Id == victim.Id) &&
            ProjectCodec.Decode(ProjectCodec.Encode(timeline)).SelectedNodes.SetEquals([survivor.Id]),
            "undoing a track deletion restores its nodes with a valid selection");
        timeline.Redo();
        check(timeline.Tracks.Count == 2 && timeline.AllKeys.All(node => node.Id != victim.Id), "redo deletes the track again");
    }

    private static void RejectDuplicateProgressFrame(Action<bool, string> check)
    {
        var timeline = new CamTimeline();
        timeline.Keys.AddRange([Node(0), Node(60)]);
        CurveModel.Ensure(timeline.ActiveTrack, timeline.Fps);
        var project = JsonNode.Parse(ProjectCodec.Encode(timeline))!;
        var keys = project["Tracks"]![0]!["Shots"]![0]!["Intervals"]![0]!["ProjectChannels"]!["Curves"]![0]!["Keys"]!.AsArray();
        JsonNode ProgressKey(double? subframe)
        {
            var key = keys[0]!.DeepClone();
            key["Id"] = Guid.NewGuid(); key["NodeId"] = null;
            key["Frame"] = 15; key["Subframe"] = subframe; key["Value"] = .25;
            return key;
        }
        keys.Insert(1, ProgressKey(null));
        keys.Insert(2, ProgressKey(15.25));

        bool rejected = false;
        try { ProjectCodec.Decode(Encoding.UTF8.GetBytes(project.ToJsonString())); }
        catch(InvalidDataException) { rejected = true; }
        check(rejected, "decoder rejects a duplicate integer timing frame with a distinct fractional time");
    }

    private static void RepeatedHeldSplits(Action<bool, string> check)
    {
        var timeline = new CamTimeline();
        timeline.Keys.AddRange([Node(0, 8), Node(300)]);
        CurveModel.Ensure(timeline.ActiveTrack, timeline.Fps);
        var shot = timeline.ActiveTrack.Shots.Single();
        shot.ActivateSimpleTiming();
        var frames = Enumerable.Range(0, 600).Select(index => index * .5f + .125f).ToArray();
        var original = shot.Intervals.Single().Clone();
        for(int frame = 16; frame <= 144; frame += 2) timeline.AddSampledNode(shot, frame);

        // Reparameterizing the spatial curves can change the arc-length approximation.
        // Compare exact timing separately, then check the subdivided poses survive serialization.
        bool ExactSubdivision(MotionInterval leg, float frame, CameraChannel channel)
        {
            double start = original.Evaluate(channel, leg.Start), end = original.Evaluate(channel, leg.End);
            double expected = end - start > 1e-14 ? (original.Evaluate(channel, frame) - start) / (end - start)
                : (frame - leg.Start) / (leg.End - leg.Start);
            return Math.Abs(leg.Evaluate(channel, frame) - expected) < 1e-8;
        }
        var restored = ProjectCodec.Decode(ProjectCodec.Encode(timeline));
        var loaded = restored.ActiveTrack.Shots.Single();
        check(restored.Keys.Count == 67, "repeated held splits save and reload beyond the old serializer depth limit");
        check(frames.All(frame => Enum.GetValues<CameraChannel>().All(channel =>
            ExactSubdivision(shot.Intervals.First(leg => frame < leg.End), frame, channel) &&
            ExactSubdivision(loaded.Intervals.First(leg => frame < leg.End), frame, channel))),
            "repeated held splits preserve normalized fractional timing before and after reload");
        check(frames.All(frame => Near(loaded.Sample(frame), shot.Sample(frame))),
            "flattened split timing preserves subdivided motion after a project round trip");
    }

    private static void ReadV1Project(Action<bool, string> check)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "held-project-v1.xcp");
        var file = XcpFile.Read(path);
        var project = ProjectCodec.Decode(file.Project!);
        var rebuilt = ShotComposer.Create(project, new PathSettings())!.BakeXcp();
        check(file.Warning == null && project.Fps == 25 && project.Keys.Count == 6 && rebuilt.Count == file.Frames.Count,
            "V1 XCP fixture restores its timeline and 30 fps playback span");
        check(rebuilt.Zip(file.Frames).All(pair => Near(pair.First, pair.Second)),
            "V1 nested split migration preserves the original playback samples");
        var v2 = ProjectCodec.Encode(project);
        check(JsonNode.Parse(v2)!["Version"]!.GetValue<int>() == 2 && ProjectCodec.Decode(v2).Keys.Count == 6,
            "a migrated V1 project can be saved and restored as V2");
    }

    private static bool Near(XcpFrame a, XcpFrame b) => Vector3.Distance(a.Pos, b.Pos) < 2e-4f &&
        1 - MathF.Abs(Quaternion.Dot(a.Rot, b.Rot)) < 2e-5f && MathF.Abs(a.Fov - b.Fov) < 2e-5f;
}
