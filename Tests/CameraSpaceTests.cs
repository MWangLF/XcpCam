using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XcpCam.Core;

namespace XcpCam.Tests;

internal static class CameraSpaceTests
{
    public static void Run(Action<bool, string> check)
    {
        // 1. SpaceBasis round-trip
        {
            var rot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(1.1f, -0.25f, 0.4f));
            var basis = new SpaceBasis(new Vector3(12.5f, -3.2f, 44.1f), rot);
            var local = new XcpFrame(new Vector3(1.5f, 2.2f, -4.0f),
                Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.7f, 0.3f, -0.15f)), 0.85f);
            var world = basis.ToWorld(local);
            var back = basis.ToLocal(world);
            check(Vector3.Distance(back.Pos, local.Pos) < 1e-4f &&
                MathF.Abs(Quaternion.Dot(back.Rot, local.Rot)) > 1f - 1e-6f &&
                MathF.Abs(back.Fov - local.Fov) < 1e-6f,
                "space: SpaceBasis local<->world round-trip");
        }

        // 2. World -> Actor in-place conversion preserves 3D Bezier curve shape & follows actor motion
        {
            var tl = new CamTimeline();
            var k0 = new Keyframe { Frame = 0, Pos = new Vector3(10, 2, 18), Rot = Quaternion.CreateFromYawPitchRoll(0.2f, 0.1f, 0f), Fov = 0.78f };
            var k1 = new Keyframe { Frame = 30, Pos = new Vector3(13, 3.5f, 15), Rot = Quaternion.CreateFromYawPitchRoll(0.8f, -0.15f, 0.05f), Fov = 0.90f };
            var k2 = new Keyframe { Frame = 60, Pos = new Vector3(15, 1.8f, 22), Rot = Quaternion.CreateFromYawPitchRoll(1.4f, 0.05f, -0.1f), Fov = 0.72f };
            tl.ActiveTrack.Keys.AddRange([k0, k1, k2]);
            CurveModel.Ensure(tl.ActiveTrack, tl.Fps);
            // Author a custom curved Bezier handle on the middle node to verify affine handle invariance.
            tl.ActiveTrack.Shots[0].SetPathHandle(k1, left: false, new Vector3(1.8f, 1.2f, -0.9f));

            var actorPos = new Vector3(12, 1, 20);
            var actorRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.95f, 0f, 0f));
            var source = new FuncCameraSpaceSource(s => s.TargetName == "Alice"
                ? new SpaceBasis(actorPos, s.FollowRotation ? actorRot : Quaternion.Identity) : null);

            var beforeComp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            var worldBefore = Enumerable.Range(0, 31).Select(i => beforeComp.Sample(i * 2)).ToArray();

            var actorSpace = CameraSpace.Actor("Alice", -1, followRotation: true);
            var actorBasis = source.Resolve(actorSpace)!.Value;
            SpaceTransform.TransformTrack(tl.ActiveTrack, tl.Fps, SpaceBasis.Identity, actorBasis);
            tl.ActiveTrack.Space = actorSpace;

            var afterComp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            float maxPosErr = 0f;
            float minKeyDot = 1f;
            float minMidDot = 1f;
            for(int i = 0; i <= 30; i++)
            {
                var p = afterComp.Sample(i * 2);
                maxPosErr = MathF.Max(maxPosErr, Vector3.Distance(worldBefore[i].Pos, p.Pos));
                float dot = MathF.Abs(Quaternion.Dot(worldBefore[i].Rot, p.Rot));
                minMidDot = MathF.Min(minMidDot, dot);
                if(i is 0 or 15 or 30) minKeyDot = MathF.Min(minKeyDot, dot);
            }
            check(maxPosErr < 1e-3f && minKeyDot > 0.99999f && minMidDot > 0.999f,
                $"space: World->Actor in-place preserves Bezier curve (posErr={maxPosErr:G3}, keyDot={minKeyDot:G6}, midDot={minMidDot:G6})");

            // Now move and rotate Alice: world samples must move and rotate rigidly with Alice.
            var newPos = new Vector3(-30, 8, 5);
            var newRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-1.2f, 0f, 0f));
            var deltaRot = Quaternion.Normalize(newRot * Quaternion.Inverse(actorRot));
            actorPos = newPos;
            actorRot = newRot;
            var movedComp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            float maxFollowErr = 0f;
            for(int i = 0; i <= 30; i++)
            {
                var expectedPos = newPos + Vector3.Transform(worldBefore[i].Pos - new Vector3(12, 1, 20), deltaRot);
                maxFollowErr = MathF.Max(maxFollowErr, Vector3.Distance(expectedPos, movedComp.Sample(i * 2).Pos));
            }
            check(maxFollowErr < 1e-3f, $"space: actor translation+rotation moves camera rigidly (err={maxFollowErr:G3})");

            // Toggle FollowRotation off (in-place): current world pose stays intact, further actor rotation is ignored.
            var beforeToggle = movedComp.Sample(30);
            var posOnlySpace = CameraSpace.Actor("Alice", -1, followRotation: false);
            SpaceTransform.TransformTrack(tl.ActiveTrack, tl.Fps, source.Resolve(actorSpace)!.Value, source.Resolve(posOnlySpace)!.Value);
            tl.ActiveTrack.Space = posOnlySpace;
            var afterToggle = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(30);
            check(Vector3.Distance(beforeToggle.Pos, afterToggle.Pos) < 1e-3f &&
                MathF.Abs(Quaternion.Dot(beforeToggle.Rot, afterToggle.Rot)) > 0.9999f,
                "space: FollowRotation off converts in place without jumping");

            actorRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(2.1f, 0f, 0f));
            var afterTurn = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(30);
            actorPos += new Vector3(5, -2, 3);
            var afterSlide = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(30);
            check(Vector3.Distance(afterTurn.Pos, afterToggle.Pos) < 1e-4f &&
                MathF.Abs(Quaternion.Dot(afterTurn.Rot, afterToggle.Rot)) > 0.9999f &&
                Vector3.Distance(afterSlide.Pos, afterToggle.Pos + new Vector3(5, -2, 3)) < 1e-4f,
                "space: FollowRotation=false ignores actor rotation and follows translation");
        }

        // 3. Actor A -> Actor B: default retarget (keep relative) vs preserve world (in-place)
        {
            var basisA = new SpaceBasis(new Vector3(10, 0, 10), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.5f, 0, 0)));
            var basisB = new SpaceBasis(new Vector3(40, 5, -20), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-1.0f, 0, 0)));
            var source = new FuncCameraSpaceSource(s => s.TargetName switch
            {
                "A" => new SpaceBasis(basisA.Pos, s.FollowRotation ? basisA.Rot : Quaternion.Identity),
                "B" => new SpaceBasis(basisB.Pos, s.FollowRotation ? basisB.Rot : Quaternion.Identity),
                _ => null,
            });

            var tl = new CamTimeline();
            tl.ActiveTrack.Space = CameraSpace.Actor("A");
            var localPos = new Vector3(0, 1.5f, 3.0f);
            var localRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.1f, -0.05f, 0f));
            tl.ActiveTrack.Keys.Add(new Keyframe { Frame = 0, Pos = localPos, Rot = localRot, Fov = 0.78f });
            CurveModel.Ensure(tl.ActiveTrack, tl.Fps);

            // Retarget to B (default): local pose unchanged, world pose moves onto B.
            tl.Snapshot();
            tl.ActiveTrack.Space = CameraSpace.Actor("B");
            var retargeted = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(0);
            var expectedOnB = basisB.ToWorld(new XcpFrame(localPos, localRot, 0.78f));
            check(Vector3.Distance(retargeted.Pos, expectedOnB.Pos) < 1e-4f &&
                MathF.Abs(Quaternion.Dot(retargeted.Rot, expectedOnB.Rot)) > 0.99999f,
                "space: Actor A->B default retargets relative pose onto B");

            // Undo brings back A; Redo restores B.
            tl.Undo();
            var afterUndo = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(0);
            var expectedOnA = basisA.ToWorld(new XcpFrame(localPos, localRot, 0.78f));
            tl.Redo();
            var afterRedo = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(0);
            check(tl.ActiveTrack.Space.TargetName == "B" &&
                Vector3.Distance(afterUndo.Pos, expectedOnA.Pos) < 1e-4f &&
                Vector3.Distance(afterRedo.Pos, expectedOnB.Pos) < 1e-4f,
                "space: Undo/Redo restores Space and poses");

            // Preserve world (in-place) A -> B: world pose stays on B's previous world pose.
            var beforeInPlace = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(0);
            SpaceTransform.TransformTrack(tl.ActiveTrack, tl.Fps, basisB, basisA);
            tl.ActiveTrack.Space = CameraSpace.Actor("A");
            var afterInPlace = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(0);
            check(Vector3.Distance(beforeInPlace.Pos, afterInPlace.Pos) < 1e-4f &&
                MathF.Abs(Quaternion.Dot(beforeInPlace.Rot, afterInPlace.Rot)) > 0.99999f,
                "space: Actor B->A preserveWorld keeps world pose unchanged");
        }

        // 4. CurveObject + FollowPath transforms cleanly in actor space
        {
            var tl = new CamTimeline();
            var curve = CurveEdit.Create(CurvePrimitive.Circle, new Vector3(10, 2, 10));
            tl.Curves.Add(curve);
            tl.ActiveTrack.Keys.AddRange([
                new Keyframe { Frame = 0, Pos = new Vector3(11, 2, 10), Rot = Quaternion.Identity, Fov = 0.78f },
                new Keyframe { Frame = 30, Pos = new Vector3(9, 2, 10), Rot = Quaternion.Identity, Fov = 0.78f },
            ]);
            tl.SetFollowPath(tl.ActiveTrack, curve);

            var actorBasis = new SpaceBasis(new Vector3(10, 0, 10), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.7f, 0, 0)));
            var source = new FuncCameraSpaceSource(s => s.TargetName == "Hero" ? actorBasis : null);
            var worldBefore = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(15);

            SpaceTransform.TransformCurve(curve, SpaceBasis.Identity, actorBasis);
            curve.Space = CameraSpace.Actor("Hero");
            SpaceTransform.TransformTrack(tl.ActiveTrack, tl.Fps, SpaceBasis.Identity, actorBasis);
            tl.ActiveTrack.Space = CameraSpace.Actor("Hero");
            var worldAfter = ShotComposer.Create(tl, new PathSettings(), null, source)!.Sample(15);
            check(Vector3.Distance(worldBefore.Pos, worldAfter.Pos) < 1e-3f,
                $"space: CurveObject + FollowPath in-place conversion (err={Vector3.Distance(worldBefore.Pos, worldAfter.Pos):G3})");
        }

        // 5. Actor space + TrackConstraint (including KeepFraming) compose in world space
        {
            var actorPos = new Vector3(20, 0, 15);
            var source = new FuncCameraSpaceSource(s => s.TargetName == "Hero" ? new SpaceBasis(actorPos, Quaternion.Identity) : null);
            var boneWorld = new Vector3(20, 1.5f, 15);
            var targets = new FuncTargetSource((_, _) => boneWorld);

            var tl = new CamTimeline();
            tl.ActiveTrack.Space = CameraSpace.Actor("Hero");
            tl.ActiveTrack.Keys.AddRange([
                new Keyframe { Frame = 0, Pos = new Vector3(0, 1.5f, 4), Rot = Quaternion.Identity, Fov = 0.78f },
                new Keyframe { Frame = 30, Pos = new Vector3(0, 1.5f, 8), Rot = Quaternion.Identity, Fov = 0.78f },
            ]);
            tl.ActiveTrack.TrackConstraints.Add(new TrackConstraint { Type = TrackType.TrackTo, KeepFraming = true, Bone = "j_kao" });
            var comp = ShotComposer.Create(tl, new PathSettings(), targets, source)!;

            var s0 = comp.Sample(0);
            var s30 = comp.Sample(30);
            var forward0 = Vector3.Transform(-Vector3.UnitZ, s0.Rot);
            var dir0 = Vector3.Normalize(boneWorld - s0.Pos);
            check(Vector3.Dot(forward0, dir0) > 0.9999f && s30.Fov < s0.Fov,
                "space: TrackConstraint + KeepFraming evaluate in world space after actor basis");
        }

        // 6. Multi-track mixed spaces (Track 0 Actor, Track 1 World) & .xcp relative export
        {
            var actorBasis = new SpaceBasis(new Vector3(5, 1, -3), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.4f, 0, 0)));
            var source = new FuncCameraSpaceSource(s => s.TargetName == "" ? actorBasis : null);
            var tl = new CamTimeline();
            // Track 1 (lower): World [0..60]
            tl.ActiveTrack.Keys.AddRange([
                new Keyframe { Frame = 0, Pos = new Vector3(0, 2, 10), Rot = Quaternion.Identity, Fov = 0.78f },
                new Keyframe { Frame = 60, Pos = new Vector3(6, 2, 10), Rot = Quaternion.Identity, Fov = 0.78f },
            ]);
            // Track 0 (higher): Actor [20..40]
            var top = tl.AddTrack();
            top.Space = CameraSpace.Actor("");
            var localCam = new XcpFrame(new Vector3(0, 1.6f, 2.5f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.2f, 0, 0)), 0.8f);
            top.Keys.AddRange([
                new Keyframe { Frame = 20, Pos = localCam.Pos, Rot = localCam.Rot, Fov = localCam.Fov },
                new Keyframe { Frame = 40, Pos = localCam.Pos, Rot = localCam.Rot, Fov = localCam.Fov },
            ]);
            var comp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            var baked = comp.BakeXcp(30);
            var rel = XcpMath.ToRelative(baked, actorBasis.Pos, actorBasis.Rot);
            // Frame 30 is covered by the Actor track bound to the same export target -> round-trips to exact localCam.
            check(Vector3.Distance(rel[30].Pos, localCam.Pos) < 1e-4f &&
                MathF.Abs(Quaternion.Dot(rel[30].Rot, localCam.Rot)) > 0.99999f &&
                Vector3.Distance(baked[0].Pos, new Vector3(0, 2, 10)) < 1e-4f,
                "space: multi-track mixed spaces compose and export .xcp cleanly");
        }

        // 7. ProjectCodec round-trip & backward compatibility with legacy projects without Space
        {
            var tl = new CamTimeline();
            tl.ActiveTrack.Space = CameraSpace.Actor("Y'shtola", 204, followRotation: false);
            tl.ActiveTrack.Keys.Add(new Keyframe { Frame = 0, Pos = new Vector3(1, 2, 3), Rot = Quaternion.Identity, Fov = 0.78f });
            var curve = CurveEdit.Create(CurvePrimitive.Bezier, new Vector3(0, 1, 0));
            curve.Space = CameraSpace.Actor("", -1, followRotation: true);
            tl.Curves.Add(curve);
            CurveModel.Ensure(tl.ActiveTrack, tl.Fps);

            var bytes = ProjectCodec.Encode(tl);
            var decoded = ProjectCodec.Decode(bytes);
            check(decoded.Tracks[0].Space.Mode == CameraSpaceMode.Actor &&
                decoded.Tracks[0].Space.TargetName == "Y'shtola" &&
                decoded.Tracks[0].Space.FollowRotation == false &&
                decoded.Curves[0].Space.Mode == CameraSpaceMode.Actor &&
                decoded.Curves[0].Space.TargetName == "" &&
                decoded.Curves[0].Space.FollowRotation == true,
                "space: ProjectCodec round-trips Track and CurveObject Space");

            // Strip "Space" from Track and CurveObject to simulate a pre-0.1.0.3 V2 project.
            var root = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!.AsObject();
            root["Tracks"]![0]!.AsObject().Remove("Space");
            root["Curves"]![0]!.AsObject().Remove("Space");
            var legacyBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
            var legacyDecoded = ProjectCodec.Decode(legacyBytes);
            check(legacyDecoded.Tracks[0].Space.IsWorld && legacyDecoded.Curves[0].Space.IsWorld,
                "space: ProjectCodec loads legacy V2 payloads without Space as World");
        }

        // 8. World -> Actor with center-on-actor shifts camera center to actor origin while keeping Bezier shape
        {
            var tl = new CamTimeline();
            var k0 = new Keyframe { Frame = 0, Pos = new Vector3(100, 10, 50), Rot = Quaternion.CreateFromYawPitchRoll(0.3f, 0.05f, 0f), Fov = 0.78f };
            var k1 = new Keyframe { Frame = 30, Pos = new Vector3(104, 13, 52), Rot = Quaternion.CreateFromYawPitchRoll(0.7f, -0.1f, 0.04f), Fov = 0.85f };
            var k2 = new Keyframe { Frame = 60, Pos = new Vector3(108, 10, 48), Rot = Quaternion.CreateFromYawPitchRoll(1.1f, 0.02f, -0.05f), Fov = 0.72f };
            tl.ActiveTrack.Keys.AddRange([k0, k1, k2]);
            CurveModel.Ensure(tl.ActiveTrack, tl.Fps);
            tl.ActiveTrack.Shots[0].SetPathHandle(k1, left: false, new Vector3(1.5f, 2.0f, -1.2f));

            check(SpaceTransform.TryTrackCenter(tl.ActiveTrack, tl.Fps, out var worldCenter)
                && Vector3.Distance(worldCenter, new Vector3(104, 11, 50)) < 1e-4f,
                "space: TryTrackCenter computes exact camera center");

            var beforeComp = ShotComposer.Create(tl, new PathSettings())!;
            var beforeSamples = Enumerable.Range(0, 31).Select(i => beforeComp.Sample(i * 2)).ToArray();

            var actorPos = new Vector3(-20, 3, 15);
            var actorRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.8f, 0f, 0f));
            var actorBasis = new SpaceBasis(actorPos, actorRot);
            var source = new FuncCameraSpaceSource(s => s.TargetName == "Bob" ? actorBasis : null);

            var shift = actorPos - worldCenter;
            SpaceTransform.TransformTrack(tl.ActiveTrack, tl.Fps, new SpaceBasis(shift, Quaternion.Identity), actorBasis);
            tl.ActiveTrack.Space = CameraSpace.Actor("Bob", -1, followRotation: true);

            check(SpaceTransform.TryTrackCenter(tl.ActiveTrack, tl.Fps, out var localCenter)
                && localCenter.Length() < 1e-4f,
                $"space: World->Actor center-on-actor puts local center at origin (len={localCenter.Length():G3})");

            var afterComp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            float maxShiftErr = 0f;
            float minRotDot = 1f;
            for(int i = 0; i <= 30; i++)
            {
                var p = afterComp.Sample(i * 2);
                maxShiftErr = MathF.Max(maxShiftErr, Vector3.Distance(beforeSamples[i].Pos + shift, p.Pos));
                minRotDot = MathF.Min(minRotDot, MathF.Abs(Quaternion.Dot(beforeSamples[i].Rot, p.Rot)));
            }
            check(maxShiftErr < 1e-3f && minRotDot > 0.999f,
                $"space: World->Actor center-on-actor preserves Bezier shape & rotation (posErr={maxShiftErr:G3}, rotDot={minRotDot:G6})");

            // Rigid translation in actor local space shifts every sample rigidly
            var localDelta = new Vector3(0.5f, 1.4f, -0.8f);
            var expectedWorldDelta = actorBasis.ToWorldVector(localDelta);
            SpaceTransform.TranslateTrack(tl.ActiveTrack, tl.Fps, localDelta);
            check(SpaceTransform.TryTrackCenter(tl.ActiveTrack, tl.Fps, out var shiftedCenter)
                && Vector3.Distance(shiftedCenter, localDelta) < 1e-4f,
                "space: TranslateTrack moves track center by exact local delta");

            var movedComp = ShotComposer.Create(tl, new PathSettings(), null, source)!;
            float maxMoveErr = 0f;
            for(int i = 0; i <= 30; i++)
            {
                var p = movedComp.Sample(i * 2);
                maxMoveErr = MathF.Max(maxMoveErr, Vector3.Distance(beforeSamples[i].Pos + shift + expectedWorldDelta, p.Pos));
            }
            check(maxMoveErr < 1e-3f, $"space: TranslateTrack preserves Bezier curve across all frames (err={maxMoveErr:G3})");
        }

        // 9. RigidDeltaScale clamps whole-group translation uniformly without squashing relative geometry
        {
            float savedLimit = NodeRange.MaxRange;
            try
            {
                NodeRange.MaxRange = 10f;
                Vector3[] pts = [new(0, 0, 0), new(6, 0, 0)];
                float scale = SpaceTransform.RigidDeltaScale(pts, new Vector3(8, 0, 0), actorSpace: true);
                check(MathF.Abs(scale - 0.5f) < 1e-4f, $"space: RigidDeltaScale clamps uniformly to boundary (scale={scale:G5})");
                float okScale = SpaceTransform.RigidDeltaScale(pts, new Vector3(2, 0, 0), actorSpace: true);
                check(MathF.Abs(okScale - 1f) < 1e-6f, "space: RigidDeltaScale keeps in-bounds delta unchanged");
            }
            finally { NodeRange.MaxRange = savedLimit; }
        }

        // 10. Rigid rotation around overall center preserves center, Bezier shape, curve points, and EditBaseline zero-drift replay
        {
            var tl = new CamTimeline();
            var k0 = new Keyframe { Frame = 0, Pos = new Vector3(10, 4, 20), Rot = Quaternion.CreateFromYawPitchRoll(0.2f, 0.05f, 0f), Fov = 0.78f };
            var k1 = new Keyframe { Frame = 30, Pos = new Vector3(14, 7, 22), Rot = Quaternion.CreateFromYawPitchRoll(0.6f, -0.08f, 0.03f), Fov = 0.85f };
            var k2 = new Keyframe { Frame = 60, Pos = new Vector3(18, 4, 18), Rot = Quaternion.CreateFromYawPitchRoll(1.0f, 0.02f, -0.04f), Fov = 0.72f };
            tl.ActiveTrack.Keys.AddRange([k0, k1, k2]);
            CurveModel.Ensure(tl.ActiveTrack, tl.Fps);
            tl.ActiveTrack.Shots[0].SetPathHandle(k1, left: false, new Vector3(1.2f, 1.8f, -0.9f));

            var curve = CurveEdit.Create(CurvePrimitive.Bezier, new Vector3(14, 5, 20));
            tl.Curves.Add(curve);
            var beforeCurvePts = curve.Splines[0].Points.Select(p => curve.ToWorld(p.Co)).ToArray();

            check(SpaceTransform.TryTrackCenter(tl.ActiveTrack, tl.Fps, out var pivot), "space: TryTrackCenter succeeds before overall rotation");
            var beforeComp = ShotComposer.Create(tl, new PathSettings())!;
            var beforeSamples = Enumerable.Range(0, 31).Select(i => beforeComp.Sample(i * 2)).ToArray();

            var baseline = tl.CaptureEditBaseline();
            const float rad = MathF.PI / 180f;
            var deltaRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(65f * rad, 15f * rad, -10f * rad));

            // Simulate multi-frame drag replay via EditBaseline before settling on final deltaRot
            var midRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-40f * rad, 25f * rad, 12f * rad));
            SpaceTransform.RotateTrack(tl.ActiveTrack, tl.Fps, pivot, midRot);
            SpaceTransform.RotateCurve(curve, pivot, midRot);
            tl.RestoreEditBaseline(baseline);

            var restoredComp = ShotComposer.Create(tl, new PathSettings())!;
            float maxRestoreErr = 0f;
            for(int i = 0; i <= 30; i++)
                maxRestoreErr = MathF.Max(maxRestoreErr, Vector3.Distance(beforeSamples[i].Pos, restoredComp.Sample(i * 2).Pos));
            check(maxRestoreErr < 1e-6f, $"space: EditBaseline restores exact pre-drag pose (err={maxRestoreErr:G3})");

            // Apply final rotation around pivot
            SpaceTransform.RotateTrack(tl.ActiveTrack, tl.Fps, pivot, deltaRot);
            SpaceTransform.RotateCurve(tl.Curves[0], pivot, deltaRot);

            check(SpaceTransform.TryTrackCenter(tl.ActiveTrack, tl.Fps, out var afterPivot)
                && Vector3.Distance(pivot, afterPivot) < 1e-4f,
                $"space: RotateTrack keeps overall center invariant (err={Vector3.Distance(pivot, afterPivot):G3})");

            var afterComp = ShotComposer.Create(tl, new PathSettings())!;
            float maxPosErr = 0f;
            float minRotDot = 1f;
            for(int i = 0; i <= 30; i++)
            {
                var p = afterComp.Sample(i * 2);
                var expectedPos = pivot + Vector3.Transform(beforeSamples[i].Pos - pivot, deltaRot);
                var expectedRot = Quaternion.Normalize(deltaRot * beforeSamples[i].Rot);
                maxPosErr = MathF.Max(maxPosErr, Vector3.Distance(expectedPos, p.Pos));
                minRotDot = MathF.Min(minRotDot, MathF.Abs(Quaternion.Dot(expectedRot, p.Rot)));
            }
            check(maxPosErr < 1e-3f && minRotDot > 0.999f,
                $"space: RotateTrack rotates Bezier curve & orientation rigidly around center (posErr={maxPosErr:G3}, rotDot={minRotDot:G6})");

            float maxCurveErr = 0f;
            var afterCurve = tl.Curves[0];
            for(int i = 0; i < beforeCurvePts.Length; i++)
            {
                var expected = pivot + Vector3.Transform(beforeCurvePts[i] - pivot, deltaRot);
                var actual = afterCurve.ToWorld(afterCurve.Splines[0].Points[i].Co);
                maxCurveErr = MathF.Max(maxCurveErr, Vector3.Distance(expected, actual));
            }
            check(maxCurveErr < 1e-4f, $"space: RotateCurve rotates curve control points rigidly around center (err={maxCurveErr:G3})");
        }

        // 11. RigidRotationScale clamps out-of-range overall rotation uniformly without squashing relative geometry
        {
            float savedLimit = NodeRange.MaxRange;
            try
            {
                NodeRange.MaxRange = 10f;
                // Center at (6, 0, 0); points at (6, 0, -4) and (6, 0, 4) start at distance sqrt(52) ~ 7.21 <= 10.
                // Rotating 90 deg around Y moves one point to (10, 0, 0) [ok] and wait: let radius be 5 so 90 deg reaches (11, 0, 0) > 10!
                var pivot = new Vector3(6, 0, 0);
                Vector3[] pts = [new(6, 0, -5), new(6, 0, 5)]; // start dist = sqrt(61) ~ 7.81 <= 10
                var rot90 = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(MathF.PI * 0.5f, 0f, 0f));
                float scale = SpaceTransform.RigidRotationScale(pts, pivot, rot90, actorSpace: true);
                check(scale > 0.05f && scale < 0.99f, $"space: RigidRotationScale clamps out-of-range rotation (scale={scale:G5})");

                var applied = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, rot90, scale));
                var p0 = pivot + Vector3.Transform(pts[0] - pivot, applied);
                var p1 = pivot + Vector3.Transform(pts[1] - pivot, applied);
                check(p0.Length() <= NodeRange.MaxRange + 1e-4f && p1.Length() <= NodeRange.MaxRange + 1e-4f,
                    $"space: RigidRotationScale keeps rotated nodes inside limit ({p0.Length():G4}, {p1.Length():G4})");
                check(MathF.Abs(Vector3.Distance(p0, p1) - Vector3.Distance(pts[0], pts[1])) < 1e-4f,
                    "space: RigidRotationScale preserves rigid distance between nodes");

                var smallRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(5f * MathF.PI / 180f, 0f, 0f));
                float okScale = SpaceTransform.RigidRotationScale(pts, pivot, smallRot, actorSpace: true);
                check(MathF.Abs(okScale - 1f) < 1e-6f, "space: RigidRotationScale keeps in-bounds rotation unchanged");
            }
            finally { NodeRange.MaxRange = savedLimit; }
        }
    }
}
