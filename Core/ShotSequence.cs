using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace XcpCam.Core;

/// <summary>A continuous shot between hard cuts, sampled from independent scalar F-curves.</summary>
public sealed class ShotSegment
{
    public required IReadOnlyList<Keyframe> Keys { get; init; }
    public required ShotCurves Curves { get; init; }
    public int Start => Curves.Start;
    public int End => Curves.End;
    public int Fps { get; init; }
    // Keeps existing drawing consumers simple; the path is now the authored curve bundle, not arc-length pacing.
    public ShotCurves? Path => Keys.Count >= 2 ? Curves : null;
    public XcpFrame SampleAt(float frame) => Curves.Sample(frame);
}

public sealed class ShotSequence
{
    public IReadOnlyList<ShotSegment> Segments { get; }
    public int Start => Segments[0].Start;
    public int End => Segments[^1].End;
    public int Fps { get; }
    private readonly int[] _cutFrames;
    public IEnumerable<int> CutFrames => _cutFrames;
    internal int CutsThrough(float frame)
    {
        int lo = 0, hi = _cutFrames.Length;
        while(lo < hi)
        {
            int mid = (lo + hi) / 2;
            if(_cutFrames[mid] <= frame) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
    public float TotalLength { get; }
    /// <summary>Enabled tracking constraints of the track (applied by <see cref="Constrain"/>).</summary>
    public IReadOnlyList<TrackConstraint> Constraints { get; private init; } = [];
    public ITrackTargetSource? Targets { get; private init; }
    public bool Tracking => Constraints.Count > 0 && Targets != null;
    public CameraSpace Space { get; private init; } = new();
    public CameraSpace? FollowCurveSpace { get; private init; }
    public bool FollowCurveOrientation { get; private init; }
    public ICameraSpaceSource? Spaces { get; private init; }
    public bool IsActorSpace => Space.IsActor || FollowCurveSpace?.IsActor == true;

    private ShotSequence(List<ShotSegment> segments, int fps)
    {
        Segments = segments; Fps = fps;
        _cutFrames = segments.SelectMany(s => s.Keys).Where(k => k.CutIn).Select(k => k.Frame).Order().ToArray();
        float length = 0;
        foreach(var s in segments)
        {
            for(int i = 0; i < s.Curves.Intervals.Count; i++)
            {
                var prev = s.Curves.SampleGeometry(i, 0).Pos;
                for(int n = 1; n <= 96; n++)
                {
                    var p = s.Curves.SampleGeometry(i, n / 96.0).Pos;
                    length += Vector3.Distance(prev, p); prev = p;
                }
            }
        }
        TotalLength = length;
    }

    public static ShotSequence? Create(CamTrack track, int fps, ITrackTargetSource? targets = null, ICameraSpaceSource? spaces = null)
    {
        CurveModel.Ensure(track, fps);
        if(track.Keys.Count == 0) return null;
        var groups = CurveModel.Groups(track);
        var followSpace = track.FollowPath is { Enabled: true } && track.FollowCurve is { } curve && !curve.Space.SameSpace(track.Space)
            ? curve.Space : null;
        return new ShotSequence(track.Shots.Select((s, i) => new ShotSegment
        { Keys = groups[i], Curves = s, Fps = fps }).ToList(), fps)
        {
            Constraints = track.TrackConstraints.Where(c => c.Enabled).ToList(),
            Targets = targets,
            Space = track.Space,
            FollowCurveSpace = followSpace,
            FollowCurveOrientation = track.FollowPath?.FollowCurve == true,
            Spaces = spaces,
        };
    }

    public bool TryBasis(out SpaceBasis basis)
    {
        if(Space.IsWorld) { basis = SpaceBasis.Identity; return true; }
        if(Spaces?.Resolve(Space) is { } resolved) { basis = resolved; return true; }
        basis = SpaceBasis.Identity;
        return false;
    }

    public bool TryFollowBasis(out SpaceBasis basis)
    {
        if(FollowCurveSpace == null) return TryBasis(out basis);
        if(FollowCurveSpace.IsWorld) { basis = SpaceBasis.Identity; return true; }
        if(Spaces?.Resolve(FollowCurveSpace) is { } resolved) { basis = resolved; return true; }
        basis = SpaceBasis.Identity;
        return false;
    }

    public bool SpaceAvailable => TryBasis(out _) && TryFollowBasis(out _);

    /// <summary>Converts a pose sampled in this track's reference frame into world space.</summary>
    public XcpFrame ToWorld(XcpFrame local)
    {
        TryBasis(out var trackBasis);
        if(FollowCurveSpace == null) return trackBasis.ToWorld(local);
        TryFollowBasis(out var curveBasis);
        var rotBasis = FollowCurveOrientation ? curveBasis : trackBasis;
        return new XcpFrame(curveBasis.ToWorldPoint(local.Pos), rotBasis.ToWorldRotation(local.Rot), local.Fov);
    }

    /// <summary>Applies the tracking constraints (after Follow Path, which is part of the curves) to a world-space pose at a frame.</summary>
    public XcpFrame Constrain(XcpFrame worldPose, float frame)
    {
        if(!Tracking) return worldPose;
        XcpFrame? first = null;
        foreach(var c in Constraints)
        {
            if(Targets!.Position(c, frame) is not { } bone) continue;
            float? framing = null;
            if(c.KeepFraming)
            {
                // the target's size on screen at the track's first node is kept
                first ??= ToWorld(Segments[0].SampleAt(Start));
                if(Targets.Position(c, Start) is { } bone0) framing = TrackSolver.Framing(first.Value, bone0 + c.TargetOffset);
            }
            worldPose = TrackSolver.Apply(c, worldPose, bone + c.TargetOffset, Targets.Aspect, framing);
        }
        return worldPose;
    }

    // Legacy callers/tests can seed a fresh curve track from captured nodes; old pacing is intentionally ignored.
    public static ShotSequence? Create(IEnumerable<Keyframe> keys, PathSettings settings, int fps)
        => Create(new CamTrack { Keys = keys.ToList() }, fps);

    public int SegmentAt(float frame)
    {
        int i = 0;
        for(int j = 1; j < Segments.Count; j++)
            if(frame >= Segments[j].Start) i = j; else break;
        return i;
    }

    /// <summary>Samples the track in its own reference space (world or actor-local).</summary>
    public (XcpFrame pose, int segment) SampleLocal(float frame)
    {
        int i = SegmentAt(frame);
        return (Segments[i].SampleAt(frame), i);
    }

    /// <summary>Samples the track and transforms the pose into world space.</summary>
    public (XcpFrame pose, int segment) Sample(float frame)
    {
        var (local, segment) = SampleLocal(frame);
        return (ToWorld(local), segment);
    }

    public float? SpeedAt(float frame)
    {
        if(frame < Start || frame > End) return null;
        float d = Fps / 60f;
        var (a, sa) = SampleLocal(frame); var (b, sb) = SampleLocal(frame + d);
        return sa != sb || CutsThrough(frame) != CutsThrough(frame + d) ? null : Vector3.Distance(a.Pos, b.Pos) / (d / Fps);
    }
}
