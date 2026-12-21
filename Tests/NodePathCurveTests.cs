using System;
using System.Linq;
using System.Numerics;
using System.Text;
using XcpCam.Core;

namespace XcpCam.Tests;

public static class NodePathCurveTests
{
    public static void Run(Action<bool, string> check)
    {
        TwoNodeMoveStaysStraight(check);
        TwoNodeHandleDragSwitchesToCurvedBezier(check);
        TwoNodeSegmentAfterCutStaysStraight(check);
        TrackLinearModeAndNewNodes(check);
        LinearHandleDragConvertsSingleLegOnly(check);
        CutCompatibilityAndPerSegmentSwitching(check);
        WholeTrackConstantSwitchBack(check);
        PlayheadCutTargetResolution(check);
        UndoRedoAndCodecCompatibility(check);
    }

    private static float MaxDeviationFromSegment(ShotCurves shot, int f0, int f1, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float lenSq = ab.LengthSquared();
        float worst = 0;
        for(int i = 1; i < 64; i++)
        {
            float f = f0 + (f1 - f0) * i / 64f;
            var p = shot.Sample(f).Pos;
            float t = lenSq > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f) : 0f;
            float d = Vector3.Distance(p, a + ab * t);
            if(d > worst) worst = d;
        }
        return worst;
    }

    private static void TwoNodeMoveStaysStraight(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 180, PathInfluence = 0 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 1, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(4, 1, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.Add(k1);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        tl.Keys.Add(k2);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        var shot = tl.ActiveTrack.Shots[0];

        float initDev = MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos);
        check(initDev < 1e-5f, $"NodePath 2-node initial straight line (dev={initDev:G3})");

        // Repeatedly drag node 2 (simulating gizmo drag frames) with PathInfluence = 0
        Vector3[] drags = [new(4, 3, 2), new(1, 4, -3), new(-5, 2, 6)];
        float worstDrag2 = 0;
        foreach(var pos in drags)
        {
            k2.Pos = pos;
            shot.WritePose(k2, new XcpFrame(k2.Pos, k2.Rot, k2.Fov), true, false, false, tl.PathInfluence);
            CurveModel.Ensure(tl.ActiveTrack, 30);
            shot = tl.ActiveTrack.Shots[0];
            worstDrag2 = MathF.Max(worstDrag2, MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos));
        }
        check(worstDrag2 < 1e-5f, $"NodePath 2-node dragging node 2 stays straight (dev={worstDrag2:G3})");

        // Now drag node 1 with PathInfluence = 0
        float worstDrag1 = 0;
        foreach(var pos in new Vector3[] { new(2, -1, 4), new(-3, 5, -2) })
        {
            k1.Pos = pos;
            shot.WritePose(k1, new XcpFrame(k1.Pos, k1.Rot, k1.Fov), true, false, false, tl.PathInfluence);
            CurveModel.Ensure(tl.ActiveTrack, 30);
            shot = tl.ActiveTrack.Shots[0];
            worstDrag1 = MathF.Max(worstDrag1, MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos));
        }
        check(worstDrag1 < 1e-5f, $"NodePath 2-node dragging node 1 stays straight (dev={worstDrag1:G3})");
    }

    private static void TwoNodeHandleDragSwitchesToCurvedBezier(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 180, PathInfluence = 0 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 1, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(6, 1, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2]);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        var shot = tl.ActiveTrack.Shots[0];

        check(shot.SetPathHandle(k1, left: false, new Vector3(2, 4, 0)), "NodePath 2-node handle drag succeeds");
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];

        float curvedDev = MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos);
        check(curvedDev > 0.5f, $"NodePath 2-node bends after handle drag (dev={curvedDev:G3})");

        // Moving node 2 after user edited node 1's handle preserves node 1's manual handle
        k2.Pos = new(6, 1, 4);
        shot.WritePose(k2, new XcpFrame(k2.Pos, k2.Rot, k2.Fov), true, false, false, tl.PathInfluence);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        var h1 = shot.PathHandles(k1)!.Value;
        check(Vector3.Distance(h1.right, new Vector3(2, 4, 0)) < 1e-4f, "NodePath 2-node manual handle survives moving opposite node");
    }

    private static void TwoNodeSegmentAfterCutStaysStraight(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 240, PathInfluence = 0 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(2, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f, CutIn = true };
        var k3 = new Keyframe { Frame = 120, Pos = new(8, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        var shot = tl.ActiveTrack.Shots[0];

        k3.Pos = new(6, 5, -4);
        shot.WritePose(k3, new XcpFrame(k3.Pos, k3.Rot, k3.Fov), true, false, false, tl.PathInfluence);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        float dev = MaxDeviationFromSegment(shot, 60, 120, k2.Pos, k3.Pos);
        check(dev < 1e-5f, $"NodePath 2-node run after hard cut stays straight while dragging (dev={dev:G3})");
    }

    private static void TrackLinearModeAndNewNodes(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 300, PathInfluence = 0 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(4, 3, 2), Rot = Quaternion.Identity, Fov = 0.8f };
        var k3 = new Keyframe { Frame = 120, Pos = new(8, 0, -2), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.Ensure(tl.ActiveTrack, 30);

        // Default 3-node path is curved Bezier
        float bezierDev = MaxDeviationFromSegment(tl.ActiveTrack.Shots[0], 0, 60, k1.Pos, k2.Pos);
        check(bezierDev > 0.1f, $"NodePath 3-node default is curved Bezier (dev={bezierDev:G3})");

        // Switch whole track to Linear
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Linear, 30);
        var shot = tl.ActiveTrack.Shots[0];
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Linear
            && shot.NodePathInterpolation(k1) == CurveInterpolation.Linear
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Linear
            && shot.NodePathInterpolation(k3) == null,
            "NodePath whole-track switch to Linear sets all outgoing legs");

        float linDev1 = MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos);
        float linDev2 = MaxDeviationFromSegment(shot, 60, 120, k2.Pos, k3.Pos);
        check(linDev1 < 1e-5f && linDev2 < 1e-5f, $"NodePath Linear 3-node legs are strictly straight (dev={linDev1:G3}, {linDev2:G3})");

        // Adding a new node inherits Linear
        var k4 = new Keyframe { Frame = 180, Pos = new(2, 6, 5), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.Add(k4);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(shot.NodePathInterpolation(k3) == CurveInterpolation.Linear, "NodePath new node on Linear track inherits Linear");
        float linDev3 = MaxDeviationFromSegment(shot, 120, 180, k3.Pos, k4.Pos);
        check(linDev3 < 1e-5f, $"NodePath newly appended Linear leg is straight (dev={linDev3:G3})");

        // Sampled insertion inside a Linear leg keeps both sub-legs Linear
        var km = tl.AddSampledNode(shot, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(shot.NodePathInterpolation(k1) == CurveInterpolation.Linear && shot.NodePathInterpolation(km) == CurveInterpolation.Linear,
            "NodePath sampled insertion inside Linear leg preserves Linear");
    }

    private static void LinearHandleDragConvertsSingleLegOnly(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 240, PathInfluence = 0 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(6, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k3 = new Keyframe { Frame = 120, Pos = new(6, 0, 6), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Linear, 30);
        var shot = tl.ActiveTrack.Shots[0];

        // Linear handles sit at exact 1/3 chord
        var state = shot.NodePathHandleState(k2)!.Value;
        check(state.LeftInterpolation == CurveInterpolation.Linear && state.RightInterpolation == CurveInterpolation.Linear
            && Vector3.Distance(state.Left, new Vector3(-2, 0, 0)) < 1e-4f
            && Vector3.Distance(state.Right, new Vector3(0, 0, 2)) < 1e-4f,
            "NodePath Linear handle state exposes 1/3 chord handles");

        // Dragging k2's right handle converts ONLY k2->k3 to Bezier, leaving k1->k2 strictly Linear
        check(shot.SetPathHandle(k2, left: false, new Vector3(0, 3, 2)), "NodePath dragging handle on Linear leg succeeds");
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(shot.NodePathInterpolation(k1) == CurveInterpolation.Linear
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Bezier,
            "NodePath dragging Linear handle converts only that leg to Bezier");
        float leg1Dev = MaxDeviationFromSegment(shot, 0, 60, k1.Pos, k2.Pos);
        float leg2Dev = MaxDeviationFromSegment(shot, 60, 120, k2.Pos, k3.Pos);
        check(leg1Dev < 1e-5f && leg2Dev > 0.3f, $"NodePath untouched leg stays straight while dragged leg curves ({leg1Dev:G3}, {leg2Dev:G3})");
    }

    private static void CutCompatibilityAndPerSegmentSwitching(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 240 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(4, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k3 = new Keyframe { Frame = 120, Pos = new(8, 0, 4), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.Ensure(tl.ActiveTrack, 30);
        var shot = tl.ActiveTrack.Shots[0];

        // Set k1->k2 to Constant (hard cut)
        check(shot.SetNodePathInterpolation(k1, CurveInterpolation.Constant), "NodePath set outgoing leg to Constant");
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(k2.CutIn && shot.NodePathInterpolation(k1) == CurveInterpolation.Constant, "NodePath Constant syncs with CutIn");
        var comp = ShotComposer.Create(tl, new PathSettings())!;
        check(comp.CutFrames.Contains(60) && comp.BakeForTimeline(30, 10).Any(k => k.Frame == 60 && k.Step),
            "NodePath Constant leg produces composer cut and Step bake");

        // Whole-track switch to Linear preserves existing hard cut AND updates its restore target
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Linear, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(k2.CutIn && shot.NodePathInterpolation(k1) == CurveInterpolation.Constant
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Linear,
            "NodePath whole-track Linear preserves existing hard cut");

        // Turning off the hard cut restores to Linear (the updated track mode)
        ConstantCuts.Set(shot, k2.Id, false);
        k2.CutIn = false;
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(!k2.CutIn && shot.NodePathInterpolation(k1) == CurveInterpolation.Linear,
            "NodePath uncutting after track mode switch restores to updated track mode");

        // Switching k1->k2 back to Bezier clears linear and produces smooth curve with k2->k3
        check(shot.SetNodePathInterpolation(k1, CurveInterpolation.Bezier), "NodePath switch single leg back to Bezier");
        CurveModel.Ensure(tl.ActiveTrack, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(shot.NodePathInterpolation(k1) == CurveInterpolation.Bezier && shot.NodePathInterpolation(k2) == CurveInterpolation.Linear,
            "NodePath per-segment Bezier switch affects only target leg");
    }

    private static void WholeTrackConstantSwitchBack(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 240 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(4, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k3 = new Keyframe { Frame = 120, Pos = new(8, 0, 4), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.Ensure(tl.ActiveTrack, 30);

        // Switch whole track to Constant
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Constant, 30);
        var shot = tl.ActiveTrack.Shots[0];
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Constant
            && k2.CutIn && k3.CutIn
            && shot.NodePathInterpolation(k1) == CurveInterpolation.Constant
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Constant,
            "NodePath whole-track Constant sets every leg to Constant/CutIn");

        // Switch whole track from Constant back to Bezier
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Bezier, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Bezier
            && !k2.CutIn && !k3.CutIn
            && shot.NodePathInterpolation(k1) == CurveInterpolation.Bezier
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Bezier,
            "NodePath whole-track Constant switches back to Bezier");

        // Switch to Constant again, then back to Linear
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Constant, 30);
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Linear, 30);
        shot = tl.ActiveTrack.Shots[0];
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Linear
            && !k2.CutIn && !k3.CutIn
            && shot.NodePathInterpolation(k1) == CurveInterpolation.Linear
            && shot.NodePathInterpolation(k2) == CurveInterpolation.Linear,
            "NodePath whole-track Constant switches back to Linear");

        // Also test 2-node track where the single leg was manually cut, then switched back via whole-track mode
        var tl2 = new CamTimeline { Length = 180 };
        var a = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var b = new Keyframe { Frame = 60, Pos = new(5, 1, 2), Rot = Quaternion.Identity, Fov = 0.8f, CutIn = true };
        tl2.Keys.AddRange([a, b]);
        CurveModel.Ensure(tl2.ActiveTrack, 30);
        CurveModel.SetTrackNodePathInterpolation(tl2.ActiveTrack, CurveInterpolation.Bezier, 30);
        check(!b.CutIn && tl2.ActiveTrack.Shots[0].NodePathInterpolation(a) == CurveInterpolation.Bezier,
            "NodePath whole-track Bezier clears single-leg Constant track");
    }

    private static void PlayheadCutTargetResolution(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 240 };
        // Track 1 (bottom after AddTrack): nodes at F0 and F60
        var low0 = new Keyframe { Frame = 0, Pos = Vector3.Zero, Rot = Quaternion.Identity, Fov = 0.8f };
        var low60 = new Keyframe { Frame = 60, Pos = new(2, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([low0, low60]);

        // Add top track (index 0): nodes at F0 and F60
        tl.AddTrack();
        var top0 = new Keyframe { Frame = 0, Pos = new(0, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var top60 = new Keyframe { Frame = 60, Pos = new(4, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([top0, top60]);

        // Add middle/extra topmost track (index 0): node only at F30
        tl.AddTrack();
        var mid30 = new Keyframe { Frame = 30, Pos = new(1, 3, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.Add(mid30);

        // Empty frame -> null
        tl.Playhead = 15;
        check(tl.ResolvePlayheadCutTarget() == null, "PlayheadCutTarget returns null on empty frame");

        // Single node on F30 -> that node
        tl.Playhead = 30;
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(), mid30), "PlayheadCutTarget picks sole node on frame");

        // Multiple tracks share F60, nothing selected on F60 -> topmost track node (top60)
        tl.Playhead = 60;
        tl.SelectNodes([]);
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(), top60), "PlayheadCutTarget defaults to topmost node when unselected");

        // Selecting an unrelated node on F30 does not override F60 topmost fallback
        tl.SelectNodes([mid30.Id]);
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(mid30), top60), "PlayheadCutTarget ignores selection on other frames");

        // Selecting lower track node on F60 -> picks lower track node (low60)
        tl.SelectNodes([low60.Id]);
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(low60), low60), "PlayheadCutTarget picks selected lower-track node at playhead");

        // Multi-selecting both F60 nodes with primary = low60 -> picks primary (low60)
        tl.SelectNodes([top60.Id, low60.Id]);
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(low60), low60), "PlayheadCutTarget prefers primary selection at playhead");

        // Multi-selecting both F60 nodes without primary -> picks topmost selected (top60)
        check(ReferenceEquals(tl.ResolvePlayheadCutTarget(null), top60), "PlayheadCutTarget picks topmost selected node when primary is null");
    }

    private static void UndoRedoAndCodecCompatibility(Action<bool, string> check)
    {
        var tl = new CamTimeline { Length = 180 };
        var k1 = new Keyframe { Frame = 0, Pos = new(0, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k2 = new Keyframe { Frame = 60, Pos = new(4, 2, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        var k3 = new Keyframe { Frame = 120, Pos = new(8, 0, 0), Rot = Quaternion.Identity, Fov = 0.8f };
        tl.Keys.AddRange([k1, k2, k3]);
        CurveModel.Ensure(tl.ActiveTrack, 30);

        tl.Snapshot();
        CurveModel.SetTrackNodePathInterpolation(tl.ActiveTrack, CurveInterpolation.Linear, 30);
        tl.Touch();
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Linear, "NodePath Undo setup is Linear");

        tl.Undo();
        CurveModel.Ensure(tl.ActiveTrack, 30);
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Bezier
            && tl.ActiveTrack.Shots[0].NodePathInterpolation(tl.Keys[0]) == CurveInterpolation.Bezier,
            "NodePath Undo restores Bezier mode");

        tl.Redo();
        CurveModel.Ensure(tl.ActiveTrack, 30);
        check(tl.ActiveTrack.NodePathInterpolation == CurveInterpolation.Linear
            && tl.ActiveTrack.Shots[0].NodePathInterpolation(tl.Keys[0]) == CurveInterpolation.Linear,
            "NodePath Redo restores Linear mode");

        // ProjectCodec round-trip
        var encoded = ProjectCodec.Encode(tl);
        var decoded = ProjectCodec.Decode(encoded);
        check(decoded.ActiveTrack.NodePathInterpolation == CurveInterpolation.Linear, "NodePath codec preserves Track NodePathInterpolation");

        // Legacy compatibility: payload without NodePathInterpolation defaults to Bezier
        string json = Encoding.UTF8.GetString(encoded);
        string stripped = System.Text.RegularExpressions.Regex.Replace(json, ",\"NodePathInterpolation\":[^,}]+", "");
        check(stripped != json, "NodePath legacy test removed NodePathInterpolation field");
        var legacyDecoded = ProjectCodec.Decode(Encoding.UTF8.GetBytes(stripped));
        check(legacyDecoded.ActiveTrack.NodePathInterpolation == CurveInterpolation.Bezier,
            "NodePath legacy project without NodePathInterpolation defaults to Bezier");
    }
}
