using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace XcpCam.Core;

/// <summary>Base coordinate frame for a camera track or curve object.</summary>
public enum CameraSpaceMode { World, Actor }

/// <summary>
/// Reference coordinate space for a camera track or curve object: either world coordinates or an actor's
/// model transform (DrawObject position / rotation, matching .xcp / XAT playback).
/// </summary>
public sealed class CameraSpace
{
    public CameraSpaceMode Mode = CameraSpaceMode.World;
    /// <summary>Character name; empty follows the current GPose target.</summary>
    public string TargetName = "";
    /// <summary>Object-table index hint for same-named characters (runtime only).</summary>
    public int TargetIndex = -1;
    /// <summary>When bound to an actor, also follow the actor's model rotation (matches .xcp / XAT).</summary>
    public bool FollowRotation = true;

    public bool IsWorld => Mode == CameraSpaceMode.World;
    public bool IsActor => Mode == CameraSpaceMode.Actor;

    public CameraSpace Clone() => new()
    {
        Mode = Mode,
        TargetName = TargetName,
        TargetIndex = TargetIndex,
        FollowRotation = FollowRotation,
    };

    /// <summary>Logical equality ignoring runtime-only index hints when World mode.</summary>
    public bool SameSpace(CameraSpace? other)
    {
        if(other == null) return false;
        if(Mode != other.Mode) return false;
        if(Mode == CameraSpaceMode.World) return true;
        return TargetName == other.TargetName && FollowRotation == other.FollowRotation &&
            (string.IsNullOrEmpty(TargetName) || TargetIndex < 0 || other.TargetIndex < 0 || TargetIndex == other.TargetIndex);
    }

    public bool SameActor(CameraSpace? other)
    {
        if(other == null || Mode != CameraSpaceMode.Actor || other.Mode != CameraSpaceMode.Actor) return false;
        return TargetName == other.TargetName &&
            (string.IsNullOrEmpty(TargetName) || TargetIndex < 0 || other.TargetIndex < 0 || TargetIndex == other.TargetIndex);
    }

    public static CameraSpace World() => new();

    public static CameraSpace Actor(string targetName = "", int targetIndex = -1, bool followRotation = true) => new()
    {
        Mode = CameraSpaceMode.Actor,
        TargetName = targetName,
        TargetIndex = targetIndex,
        FollowRotation = followRotation,
    };
}

/// <summary>World-space rigid transform of a reference coordinate frame.</summary>
public readonly record struct SpaceBasis(Vector3 Pos, Quaternion Rot)
{
    public static readonly SpaceBasis Identity = new(Vector3.Zero, Quaternion.Identity);

    public bool IsIdentity => Pos == Vector3.Zero &&
        (Rot == Quaternion.Identity || MathF.Abs(Quaternion.Dot(Quaternion.Normalize(Rot), Quaternion.Identity)) > 1f - 1e-7f);

    public Vector3 ToWorldPoint(Vector3 local)
    {
        if(IsIdentity) return local;
        return Vector3.Transform(local, Rot) + Pos;
    }

    public Vector3 ToWorldVector(Vector3 local)
        => IsIdentity ? local : Vector3.Transform(local, Rot);

    public Quaternion ToWorldRotation(Quaternion local)
    {
        var q = Quaternion.Normalize(local);
        return IsIdentity ? q : Quaternion.Normalize(Rot * q);
    }

    public XcpFrame ToWorld(XcpFrame local)
        => IsIdentity ? local : new(ToWorldPoint(local.Pos), ToWorldRotation(local.Rot), local.Fov);

    public Vector3 ToLocalPoint(Vector3 world)
    {
        if(IsIdentity) return world;
        var inv = Quaternion.Inverse(Quaternion.Normalize(Rot));
        return Vector3.Transform(world - Pos, inv);
    }

    public Vector3 ToLocalVector(Vector3 world)
    {
        if(IsIdentity) return world;
        var inv = Quaternion.Inverse(Quaternion.Normalize(Rot));
        return Vector3.Transform(world, inv);
    }

    public Quaternion ToLocalRotation(Quaternion world)
    {
        var q = Quaternion.Normalize(world);
        if(IsIdentity) return q;
        var inv = Quaternion.Inverse(Quaternion.Normalize(Rot));
        return Quaternion.Normalize(inv * q);
    }

    public XcpFrame ToLocal(XcpFrame world)
        => IsIdentity ? world : new(ToLocalPoint(world.Pos), ToLocalRotation(world.Rot), world.Fov);

    public bool ApproximatelyEquals(SpaceBasis other)
        => Vector3.DistanceSquared(Pos, other.Pos) < 1e-10f &&
            MathF.Abs(Quaternion.Dot(Quaternion.Normalize(Rot), Quaternion.Normalize(other.Rot))) > 1f - 1e-7f;
}

/// <summary>Resolves the current world-space model transform for a <see cref="CameraSpace"/>.</summary>
public interface ICameraSpaceSource
{
    /// <summary>World mode always returns <see cref="SpaceBasis.Identity"/>; Actor mode returns null when unavailable.</summary>
    SpaceBasis? Resolve(CameraSpace space);
}

/// <summary>Delegate-backed space source for tests and headless usage.</summary>
public sealed class FuncCameraSpaceSource(Func<CameraSpace, SpaceBasis?> resolve) : ICameraSpaceSource
{
    public SpaceBasis? Resolve(CameraSpace space)
        => space.IsWorld ? SpaceBasis.Identity : resolve(space);
}

/// <summary>
/// Exact rigid-body re-expression of tracks, curves and spatial F-curves from one reference basis to another,
/// keeping every world-space camera pose and Bezier curve shape intact.
/// </summary>
public static class SpaceTransform
{
    private const float Rad = MathF.PI / 180f;
    private const float Deg = 180f / MathF.PI;

    public static void TransformCurve(CurveObject curve, SpaceBasis oldBasis, SpaceBasis newBasis)
    {
        if(oldBasis.ApproximatelyEquals(newBasis)) return;
        var deltaRot = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(newBasis.Rot)) * Quaternion.Normalize(oldBasis.Rot));
        curve.Location = newBasis.ToLocalPoint(oldBasis.ToWorldPoint(curve.Location));
        curve.Rotation = Quaternion.Normalize(deltaRot * Quaternion.Normalize(curve.Rotation));
        curve.Touch();
    }

    public static void TranslateCurve(CurveObject curve, Vector3 delta)
    {
        if(!XcpMath.IsFinite(delta) || delta.LengthSquared() < 1e-14f) return;
        curve.Location += delta;
        curve.Touch();
    }

    public static void TranslateTrack(CamTrack track, int fps, Vector3 delta)
    {
        if(!XcpMath.IsFinite(delta) || delta.LengthSquared() < 1e-14f) return;
        TransformTrack(track, fps, new SpaceBasis(delta, Quaternion.Identity), SpaceBasis.Identity);
    }

    private static bool TryNormalizeDeltaRotation(Quaternion deltaRot, out Quaternion q)
    {
        q = Quaternion.Identity;
        if(!float.IsFinite(deltaRot.X) || !float.IsFinite(deltaRot.Y) ||
            !float.IsFinite(deltaRot.Z) || !float.IsFinite(deltaRot.W))
            return false;
        if(deltaRot.LengthSquared() < 1e-12f) return false;
        q = Quaternion.Normalize(deltaRot);
        if(q.W < 0f) q = -q;
        return MathF.Abs(q.W) < 1f - 1e-7f;
    }

    private static SpaceBasis RotateBasis(Vector3 pivot, Quaternion q)
        => new(pivot - Vector3.Transform(pivot, q), q);

    public static void RotateCurve(CurveObject curve, Vector3 pivot, Quaternion deltaRot)
    {
        if(!XcpMath.IsFinite(pivot) || !TryNormalizeDeltaRotation(deltaRot, out var q)) return;
        TransformCurve(curve, RotateBasis(pivot, q), SpaceBasis.Identity);
    }

    public static void RotateTrack(CamTrack track, int fps, Vector3 pivot, Quaternion deltaRot)
    {
        if(!XcpMath.IsFinite(pivot) || !TryNormalizeDeltaRotation(deltaRot, out var q)) return;
        TransformTrack(track, fps, RotateBasis(pivot, q), SpaceBasis.Identity);
    }

    public static Vector3 CurveCenter(CurveObject curve)
    {
        var points = curve.Splines.SelectMany(s => s.Points).ToList();
        if(points.Count == 0) return curve.Location;
        return curve.ToWorld(points.Aggregate(Vector3.Zero, (sum, p) => sum + p.Co) / points.Count);
    }

    /// <summary>Computes the average position of a track's camera nodes in the track's own reference space.</summary>
    public static bool TryTrackCenter(CamTrack track, int fps, out Vector3 center)
    {
        if(track.Keys.Count == 0) { center = Vector3.Zero; return false; }
        CurveModel.Ensure(track, fps);
        var sum = Vector3.Zero;
        foreach(var key in track.Keys)
        {
            var shot = track.Shots.FirstOrDefault(s => s.SeededNodes.Contains(key.Id));
            sum += shot != null ? shot.NodePose(key).Pos : key.Pos;
        }
        center = sum / track.Keys.Count;
        return true;
    }

    /// <summary>
    /// Computes the maximum fraction in [0, 1] of <paramref name="delta"/> that keeps every position inside
    /// <see cref="NodeRange"/>, preserving rigid-body relative geometry instead of squashing individual nodes.
    /// </summary>
    public static float RigidDeltaScale(IReadOnlyList<Vector3> positions, Vector3 delta, bool actorSpace)
    {
        if(positions.Count == 0 || !XcpMath.IsFinite(delta) || delta.LengthSquared() < 1e-14f) return 1f;
        bool Fits(float t)
        {
            var step = delta * t;
            for(int i = 0; i < positions.Count; i++)
            {
                var next = positions[i] + step;
                var clamped = actorSpace ? NodeRange.Clamp(next) : NodeRange.ClampWorld(next);
                if(Vector3.DistanceSquared(clamped, next) > 1e-8f) return false;
            }
            return true;
        }
        if(Fits(1f)) return 1f;
        if(!Fits(0f)) return 0f;
        float lo = 0f, hi = 1f;
        for(int i = 0; i < 24; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if(Fits(mid)) lo = mid; else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// Computes the maximum fraction in [0, 1] of <paramref name="deltaRot"/> around <paramref name="pivot"/>
    /// that keeps every position inside <see cref="NodeRange"/>, preserving rigid-body relative geometry.
    /// </summary>
    public static float RigidRotationScale(IReadOnlyList<Vector3> positions, Vector3 pivot, Quaternion deltaRot, bool actorSpace)
    {
        if(positions.Count == 0 || !XcpMath.IsFinite(pivot) || !TryNormalizeDeltaRotation(deltaRot, out var q)) return 1f;
        bool Fits(float t)
        {
            var qt = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, q, t));
            for(int i = 0; i < positions.Count; i++)
            {
                var next = pivot + Vector3.Transform(positions[i] - pivot, qt);
                var clamped = actorSpace ? NodeRange.Clamp(next) : NodeRange.ClampWorld(next);
                if(Vector3.DistanceSquared(clamped, next) > 1e-8f) return false;
            }
            return true;
        }
        if(Fits(1f)) return 1f;
        if(!Fits(0f)) return 0f;
        float lo = 0f, hi = 1f;
        for(int i = 0; i < 24; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if(Fits(mid)) lo = mid; else hi = mid;
        }
        return lo;
    }

    public static void TransformTrack(CamTrack track, int fps, SpaceBasis oldBasis, SpaceBasis newBasis)
    {
        if(oldBasis.ApproximatelyEquals(newBasis)) return;
        var deltaRot = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(newBasis.Rot)) * Quaternion.Normalize(oldBasis.Rot));
        bool rotated = MathF.Abs(Quaternion.Dot(deltaRot, Quaternion.Identity)) < 1f - 1e-7f;

        Vector3 MapPoint(Vector3 p) => newBasis.ToLocalPoint(oldBasis.ToWorldPoint(p));
        Vector3 MapVector(Vector3 v) => rotated ? Vector3.Transform(v, deltaRot) : v;
        Quaternion MapRotation(Quaternion q) => rotated ? Quaternion.Normalize(deltaRot * Quaternion.Normalize(q)) : Quaternion.Normalize(q);

        foreach(var key in track.Keys)
        {
            key.Pos = MapPoint(key.Pos);
            key.Rot = MapRotation(key.Rot);
        }

        foreach(var shot in track.Shots)
            shot.TransformSpace(MapPoint, MapVector, MapRotation, rotated, track.FollowPath?.FollowCurve == true);

        CurveModel.Ensure(track, fps);
    }

    /// <summary>Rigid-transforms three coupled scalar F-curves representing a 3D point or vector.</summary>
    internal static void TransformVectorCurves(FCurve cx, FCurve cy, FCurve cz, Func<Vector3, Vector3> mapPoint, Func<Vector3, Vector3> mapVector)
    {
        cx.Sort(); cy.Sort(); cz.Sort();
        if(cx.Keys.Count == 0 && cy.Keys.Count == 0 && cz.Keys.Count == 0) return;

        AlignTimes(cx, cy, cz);
        int n = cx.Keys.Count;
        for(int i = 0; i < n; i++)
        {
            var kx = cx.Keys[i]; var ky = cy.Keys[i]; var kz = cz.Keys[i];
            var p = mapPoint(new Vector3((float)kx.Value, (float)ky.Value, (float)kz.Value));
            kx.Value = p.X; ky.Value = p.Y; kz.Value = p.Z;

            TransformHandle(kx, ky, kz, right: false, mapVector);
            TransformHandle(kx, ky, kz, right: true, mapVector);
        }
    }

    private static void TransformHandle(CurveKey kx, CurveKey ky, CurveKey kz, bool right, Func<Vector3, Vector3> mapVector)
    {
        var hx = right ? kx.Right : kx.Left;
        var hy = right ? ky.Right : ky.Left;
        var hz = right ? kz.Right : kz.Left;

        // When all three channels share the same handle X (standard node path), rotate the delta vector directly.
        if(MathF.Abs(hx.X - hy.X) <= 1e-4f && MathF.Abs(hx.X - hz.X) <= 1e-4f)
        {
            var v = mapVector(new Vector3(hx.Y, hy.Y, hz.Y));
            if(right) { kx.Right = new(hx.X, v.X); ky.Right = new(hy.X, v.Y); kz.Right = new(hz.X, v.Z); }
            else { kx.Left = new(hx.X, v.X); ky.Left = new(hy.X, v.Y); kz.Left = new(hz.X, v.Z); }
            return;
        }

        // Different handle X spans (e.g. imported intermediate keys): rotate the slope dP/dt and restore each X span.
        float sx = MathF.Abs(hx.X) > 1e-6f ? hx.Y / hx.X : 0f;
        float sy = MathF.Abs(hy.X) > 1e-6f ? hy.Y / hy.X : 0f;
        float sz = MathF.Abs(hz.X) > 1e-6f ? hz.Y / hz.X : 0f;
        var slope = mapVector(new Vector3(sx, sy, sz));
        if(right)
        {
            kx.Right = new(hx.X, slope.X * hx.X);
            ky.Right = new(hy.X, slope.Y * hy.X);
            kz.Right = new(hz.X, slope.Z * hz.X);
        }
        else
        {
            kx.Left = new(hx.X, slope.X * hx.X);
            ky.Left = new(hy.X, slope.Y * hy.X);
            kz.Left = new(hz.X, slope.Z * hz.X);
        }
    }

    /// <summary>Left-multiplies the rotation represented by Yaw/Pitch/Roll F-curves by a constant rotation.</summary>
    internal static void TransformRotationCurves(FCurve cyaw, FCurve cpitch, FCurve croll, Func<Quaternion, Quaternion> mapRotation)
    {
        cyaw.Sort(); cpitch.Sort(); croll.Sort();
        if(cyaw.Keys.Count == 0 && cpitch.Keys.Count == 0 && croll.Keys.Count == 0) return;

        AlignTimes(cyaw, cpitch, croll);
        int n = cyaw.Keys.Count;

        // Snapshot original curves for finite-difference derivative matching on manual handles.
        var oldYaw = cyaw.Clone(); var oldPitch = cpitch.Clone(); var oldRoll = croll.Clone();

        Vector3? prevEuler = null;
        var newEulers = new Vector3[n];
        for(int i = 0; i < n; i++)
        {
            var qOld = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(
                (float)cyaw.Keys[i].Value * Rad,
                (float)cpitch.Keys[i].Value * Rad,
                (float)croll.Keys[i].Value * Rad));
            var qNew = mapRotation(qOld);
            var e = ShotCurves.Euler(qNew, prevEuler);
            newEulers[i] = e;
            prevEuler = e;
            cyaw.Keys[i].Value = e.X;
            cpitch.Keys[i].Value = e.Y;
            croll.Keys[i].Value = e.Z;
        }

        // Preserve non-automatic handle slopes by sampling the transformed orientation just before/after each key.
        Vector3 SampleMapped(double t, Vector3 near)
        {
            var q = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(
                (float)oldYaw.EvaluateOrdered(t) * Rad,
                (float)oldPitch.EvaluateOrdered(t) * Rad,
                (float)oldRoll.EvaluateOrdered(t) * Rad));
            return ShotCurves.Euler(mapRotation(q), near);
        }

        for(int i = 0; i < n; i++)
        {
            double t = cyaw.Keys[i].Time;
            var e0 = newEulers[i];
            if(i > 0)
            {
                double dt = Math.Min(0.05, (t - cyaw.Keys[i - 1].Time) * 0.01);
                if(dt > 1e-6)
                {
                    var slope = (e0 - SampleMapped(t - dt, e0)) / (float)dt;
                    ApplyLeftSlope(cyaw.Keys[i], slope.X);
                    ApplyLeftSlope(cpitch.Keys[i], slope.Y);
                    ApplyLeftSlope(croll.Keys[i], slope.Z);
                }
            }
            if(i + 1 < n)
            {
                double dt = Math.Min(0.05, (cyaw.Keys[i + 1].Time - t) * 0.01);
                if(dt > 1e-6)
                {
                    var slope = (SampleMapped(t + dt, e0) - e0) / (float)dt;
                    ApplyRightSlope(cyaw.Keys[i], slope.X);
                    ApplyRightSlope(cpitch.Keys[i], slope.Y);
                    ApplyRightSlope(croll.Keys[i], slope.Z);
                }
            }
        }

        cyaw.RecalculateHandles();
        cpitch.RecalculateHandles();
        croll.RecalculateHandles();

        static void ApplyLeftSlope(CurveKey k, float slope)
        {
            if(k.Mode is HandleMode.Free or HandleMode.Aligned)
                k.Left = new Vector2(k.Left.X, slope * k.Left.X);
        }

        static void ApplyRightSlope(CurveKey k, float slope)
        {
            if(k.Mode is HandleMode.Free or HandleMode.Aligned)
                k.Right = new Vector2(k.Right.X, slope * k.Right.X);
        }
    }

    private static void AlignTimes(FCurve a, FCurve b, FCurve c)
    {
        if(SameTimes(a, b) && SameTimes(a, c)) return;
        var times = new SortedSet<double>();
        foreach(var k in a.Keys) times.Add(k.Time);
        foreach(var k in b.Keys) times.Add(k.Time);
        foreach(var k in c.Keys) times.Add(k.Time);
        InsertMissing(a, times);
        InsertMissing(b, times);
        InsertMissing(c, times);
    }

    private static bool SameTimes(FCurve a, FCurve b)
    {
        if(a.Keys.Count != b.Keys.Count) return false;
        for(int i = 0; i < a.Keys.Count; i++)
            if(a.Keys[i].Time != b.Keys[i].Time) return false;
        return true;
    }

    private static void InsertMissing(FCurve curve, SortedSet<double> times)
    {
        var modes = curve.Keys.ToDictionary(k => k.Id, k => k.Mode);
        bool inserted = false;
        foreach(double t in times)
        {
            if(curve.Keys.Any(k => k.Time == t)) continue;
            curve.InsertPreserving(t);
            inserted = true;
        }
        if(inserted)
            foreach(var k in curve.Keys)
                if(modes.TryGetValue(k.Id, out var mode)) k.Mode = mode;
        curve.Sort();
    }
}
