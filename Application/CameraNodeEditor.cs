using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed class CameraNodeEditor(CamTimeline _tl, CameraComposition composition, EditorPlayback playback,
    ITargetManager _targets, ICameraSpaceSource _spaces, IPluginLog _log, Action<string, bool> setStatus)
{
    private Keyframe? _primarySelection;
    public int AppendGapFrames { get; set; } = 60;
    public bool UseProjectionFov { get; set; } = true;

    public Keyframe? Selected
    {
        get => _primarySelection != null && _tl.AllKeys.Contains(_primarySelection) &&
            (_tl.SelectedNodes.Count == 0 || _tl.SelectedNodes.Contains(_primarySelection.Id))
            ? _primarySelection : _tl.AllKeys.FirstOrDefault(k => _tl.SelectedNodes.Contains(k.Id));
        set => _primarySelection = value;
    }

    public bool TryBasis(CamTrack? track, out SpaceBasis basis)
    {
        var space = track?.Space;
        if(space == null || space.IsWorld) { basis = SpaceBasis.Identity; return true; }
        if(_spaces.Resolve(space) is { } resolved) { basis = resolved; return true; }
        basis = SpaceBasis.Identity;
        return false;
    }

    public Vector3 ClampForTrack(CamTrack? track, Vector3 pos)
        => track?.Space.IsActor == true ? NodeRange.Clamp(pos) : NodeRange.ClampWorld(pos);

    private static bool NeedsConvert(CameraSpace oldSpace, CameraSpace target, bool preserveWorld)
        => oldSpace.IsWorld || target.IsWorld || oldSpace.SameActor(target) || preserveWorld;

    private CurveObject? ExclusiveFollowCurve(CamTrack track, out bool sharedCurve)
    {
        sharedCurve = false;
        if(track.FollowPath is not { } fp || _tl.Curves.FirstOrDefault(c => c.Id == fp.CurveId) is not { } curve)
            return null;
        if(_tl.Tracks.Count(t => t.FollowPath?.CurveId == curve.Id) == 1) return curve;
        sharedCurve = true;
        return null;
    }

    private List<Vector3> TrackNodePositions(CamTrack track)
    {
        if(track.Keys.Count == 0) return [];
        CurveModel.Ensure(track, _tl.Fps);
        var list = new List<Vector3>(track.Keys.Count);
        foreach(var k in track.Keys)
        {
            var shot = track.Shots.FirstOrDefault(s => s.SeededNodes.Contains(k.Id));
            list.Add(shot != null ? shot.NodePose(k).Pos : k.Pos);
        }
        return list;
    }

    /// <summary>Switches one track's base coordinate space (and its exclusive Follow Path curve, if any).</summary>
    public bool SwitchTrackSpace(CamTrack track, CameraSpace target, bool preserveWorld, bool centerOnActor = false)
    {
        if(track.Space.SameSpace(target)) return true;
        if(_spaces.Resolve(target) is not { } newBasis)
        {
            setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(target)), true);
            return false;
        }

        bool convert = NeedsConvert(track.Space, target, preserveWorld);
        SpaceBasis oldBasis = SpaceBasis.Identity;
        if(convert && track.Keys.Count > 0)
        {
            if(_spaces.Resolve(track.Space) is not { } resolved)
            {
                setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(track.Space)), true);
                return false;
            }
            oldBasis = resolved;
        }

        var linkedCurve = ExclusiveFollowCurve(track, out bool sharedCurve);
        SpaceBasis oldCurveBasis = SpaceBasis.Identity;
        bool convertCurve = false;
        if(linkedCurve != null)
        {
            convertCurve = NeedsConvert(linkedCurve.Space, target, preserveWorld);
            if(convertCurve)
            {
                if(_spaces.Resolve(linkedCurve.Space) is not { } cb)
                {
                    setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(linkedCurve.Space)), true);
                    return false;
                }
                oldCurveBasis = cb;
            }
        }

        bool centered = false;
        if(centerOnActor && track.Space.IsWorld && target.IsActor)
        {
            bool hasCenter = SpaceTransform.TryTrackCenter(track, _tl.Fps, out var worldCenter);
            if(!hasCenter && linkedCurve != null && linkedCurve.Space.IsWorld)
            {
                worldCenter = SpaceTransform.CurveCenter(linkedCurve);
                hasCenter = true;
            }
            if(hasCenter)
            {
                var shifted = new SpaceBasis(newBasis.Pos - worldCenter, Quaternion.Identity);
                oldBasis = shifted;
                if(linkedCurve != null && linkedCurve.Space.IsWorld) oldCurveBasis = shifted;
                centered = true;
            }
        }

        _tl.Snapshot();
        if(linkedCurve != null)
        {
            if(convertCurve) SpaceTransform.TransformCurve(linkedCurve, oldCurveBasis, newBasis);
            linkedCurve.Space = target.Clone();
        }
        if(convert && track.Keys.Count > 0) SpaceTransform.TransformTrack(track, _tl.Fps, oldBasis, newBasis);
        track.Space = target.Clone();
        if(Selected is { } sel && _tl.TrackOf(sel) == track) RefreshNodePose(sel);
        _tl.Touch();

        string label = CameraComposition.SpaceLabel(target);
        string msg = centered
            ? I18n.T("space.status_track_centered", track.Name, label)
            : convert
                ? I18n.T("space.status_track_converted", track.Name, label)
                : I18n.T("space.status_track_applied", track.Name, label);
        if(sharedCurve) msg += " " + I18n.T("space.status_shared_curve_kept");
        setStatus(msg, false);
        return true;
    }

    /// <summary>Switches every track and curve object in the project to the same base coordinate space.</summary>
    public bool SwitchProjectSpace(CameraSpace target, bool preserveWorld, bool centerOnActor = false)
    {
        if(_tl.Tracks.All(t => t.Space.SameSpace(target)) && _tl.Curves.All(c => c.Space.SameSpace(target)))
            return true;

        if(_spaces.Resolve(target) is not { } newBasis)
        {
            setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(target)), true);
            return false;
        }

        // When centering World -> Actor at project scope, shift all World tracks & curves together by their shared camera center.
        SpaceBasis? shiftedWorldBasis = null;
        if(centerOnActor && target.IsActor)
        {
            var worldSum = Vector3.Zero;
            int worldCount = 0;
            foreach(var track in _tl.Tracks)
            {
                if(!track.Space.IsWorld || track.Keys.Count == 0) continue;
                foreach(var p in TrackNodePositions(track)) { worldSum += p; worldCount++; }
            }
            if(worldCount == 0)
            {
                foreach(var curve in _tl.Curves)
                {
                    if(!curve.Space.IsWorld) continue;
                    worldSum += SpaceTransform.CurveCenter(curve);
                    worldCount++;
                }
            }
            if(worldCount > 0)
                shiftedWorldBasis = new SpaceBasis(newBasis.Pos - worldSum / worldCount, Quaternion.Identity);
        }

        var trackPlans = new List<(CamTrack track, bool convert, SpaceBasis oldBasis)>(_tl.Tracks.Count);
        foreach(var track in _tl.Tracks)
        {
            if(track.Space.SameSpace(target)) continue;
            bool convert = NeedsConvert(track.Space, target, preserveWorld);
            SpaceBasis oldBasis = SpaceBasis.Identity;
            if(convert && track.Keys.Count > 0)
            {
                if(track.Space.IsWorld && shiftedWorldBasis is { } shifted)
                    oldBasis = shifted;
                else if(_spaces.Resolve(track.Space) is { } resolved)
                    oldBasis = resolved;
                else
                {
                    setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(track.Space)), true);
                    return false;
                }
            }
            trackPlans.Add((track, convert, oldBasis));
        }

        var curvePlans = new List<(CurveObject curve, bool convert, SpaceBasis oldBasis)>(_tl.Curves.Count);
        foreach(var curve in _tl.Curves)
        {
            if(curve.Space.SameSpace(target)) continue;
            bool convert = NeedsConvert(curve.Space, target, preserveWorld);
            SpaceBasis oldBasis = SpaceBasis.Identity;
            if(convert)
            {
                if(curve.Space.IsWorld && shiftedWorldBasis is { } shifted)
                    oldBasis = shifted;
                else if(_spaces.Resolve(curve.Space) is { } resolved)
                    oldBasis = resolved;
                else
                {
                    setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(curve.Space)), true);
                    return false;
                }
            }
            curvePlans.Add((curve, convert, oldBasis));
        }

        _tl.Snapshot();
        foreach(var (curve, convert, oldBasis) in curvePlans)
        {
            if(convert) SpaceTransform.TransformCurve(curve, oldBasis, newBasis);
            curve.Space = target.Clone();
        }
        foreach(var (track, convert, oldBasis) in trackPlans)
        {
            if(convert && track.Keys.Count > 0) SpaceTransform.TransformTrack(track, _tl.Fps, oldBasis, newBasis);
            track.Space = target.Clone();
        }
        if(Selected is { } sel) RefreshNodePose(sel);
        _tl.Touch();

        bool anyApplied = trackPlans.Any(p => !p.convert) || curvePlans.Any(p => !p.convert);
        string label = CameraComposition.SpaceLabel(target);
        string msg = shiftedWorldBasis.HasValue
            ? I18n.T("space.status_project_centered", label)
            : I18n.T(anyApplied ? "space.status_project_applied" : "space.status_project_converted", label);
        setStatus(msg, false);
        return true;
    }

    /// <summary>
    /// Computes the overall center position of the current track or entire project for display and translation.
    /// Uses the shared reference space when uniform, or world space when project tracks use mixed spaces.
    /// </summary>
    public bool TryGetScopeCenter(bool wholeProject, out Vector3 center, out bool isWorldDisplay, out bool missingActor)
    {
        center = Vector3.Zero;
        missingActor = false;
        if(!wholeProject)
        {
            var track = _tl.ActiveTrack;
            isWorldDisplay = track.Space.IsWorld;
            if(track.Space.IsActor && _spaces.Resolve(track.Space) == null) missingActor = true;
            if(SpaceTransform.TryTrackCenter(track, _tl.Fps, out center)) return true;
            var linked = ExclusiveFollowCurve(track, out _);
            if(linked != null && linked.Space.SameSpace(track.Space))
            {
                center = SpaceTransform.CurveCenter(linked);
                return true;
            }
            return false;
        }

        var tracksWithNodes = _tl.Tracks.Where(t => t.Keys.Count > 0).ToList();
        var spaces = tracksWithNodes.Select(t => t.Space)
            .Concat(tracksWithNodes.Count == 0 ? _tl.Curves.Select(c => c.Space) : [])
            .ToList();
        if(spaces.Count == 0)
        {
            isWorldDisplay = _tl.ActiveTrack.Space.IsWorld;
            return false;
        }

        var firstSpace = spaces[0];
        bool uniform = spaces.All(s => s.SameSpace(firstSpace));
        if(uniform)
        {
            isWorldDisplay = firstSpace.IsWorld;
            if(firstSpace.IsActor && _spaces.Resolve(firstSpace) == null) missingActor = true;
            var sum = Vector3.Zero;
            int count = 0;
            if(tracksWithNodes.Count > 0)
            {
                foreach(var t in tracksWithNodes)
                    foreach(var p in TrackNodePositions(t)) { sum += p; count++; }
            }
            else
            {
                foreach(var c in _tl.Curves) { sum += SpaceTransform.CurveCenter(c); count++; }
            }
            if(count == 0) return false;
            center = sum / count;
            return true;
        }

        isWorldDisplay = true;
        var worldSum = Vector3.Zero;
        int worldCount = 0;
        if(tracksWithNodes.Count > 0)
        {
            foreach(var t in tracksWithNodes)
            {
                if(!TryBasis(t, out var basis)) { missingActor = true; return false; }
                foreach(var p in TrackNodePositions(t)) { worldSum += basis.ToWorldPoint(p); worldCount++; }
            }
        }
        else
        {
            foreach(var c in _tl.Curves)
            {
                if(_spaces.Resolve(c.Space) is not { } basis) { missingActor = true; return false; }
                worldSum += basis.ToWorldPoint(SpaceTransform.CurveCenter(c));
                worldCount++;
            }
        }
        if(worldCount == 0) return false;
        center = worldSum / worldCount;
        return true;
    }

    /// <summary>Rigidly translates all cameras and associated curves in the active track or entire project.</summary>
    public bool TranslateScope(bool wholeProject, Vector3 delta, bool deltaInWorld, bool snapshot = true)
    {
        if(!XcpMath.IsFinite(delta) || delta.LengthSquared() < 1e-14f) return false;

        if(!wholeProject)
        {
            var track = _tl.ActiveTrack;
            var linked = ExclusiveFollowCurve(track, out bool sharedCurve);
            bool hasNodes = track.Keys.Count > 0;
            if(!hasNodes && linked == null) return false;

            Vector3 localDelta = delta;
            if(deltaInWorld && track.Space.IsActor)
            {
                if(!TryBasis(track, out var basis))
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
                    return false;
                }
                localDelta = basis.ToLocalVector(delta);
            }

            float scale = hasNodes ? SpaceTransform.RigidDeltaScale(TrackNodePositions(track), localDelta, track.Space.IsActor) : 1f;
            if(scale < 1f) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
            if(scale <= 1e-6f) return false;
            var applied = localDelta * scale;

            Vector3? curveDelta = null;
            if(linked != null)
            {
                if(linked.Space.SameSpace(track.Space)) curveDelta = applied;
                else if(TryBasis(track, out var tb) && _spaces.Resolve(linked.Space) is { } cb)
                    curveDelta = cb.ToLocalVector(tb.ToWorldVector(applied));
            }

            if(snapshot) _tl.Snapshot();
            if(hasNodes) SpaceTransform.TranslateTrack(track, _tl.Fps, applied);
            if(linked != null && curveDelta is { } cd) SpaceTransform.TranslateCurve(linked, cd);
            if(Selected is { } sel && _tl.TrackOf(sel) == track) RefreshNodePose(sel);
            _tl.Touch();
            if(sharedCurve && scale >= 1f) setStatus(I18n.T("space.status_shared_curve_kept"), false);
            return true;
        }

        // Whole project translation: compute per-track / per-curve deltas and apply one unified rigid scale factor.
        var trackMoves = new List<(CamTrack track, Vector3 localDelta, List<Vector3> positions)>(_tl.Tracks.Count);
        var curveMoves = new List<(CurveObject curve, Vector3 localDelta)>(_tl.Curves.Count);
        float minScale = 1f;

        foreach(var track in _tl.Tracks)
        {
            if(track.Keys.Count == 0) continue;
            Vector3 localDelta = delta;
            if(deltaInWorld && track.Space.IsActor)
            {
                if(!TryBasis(track, out var basis))
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
                    return false;
                }
                localDelta = basis.ToLocalVector(delta);
            }
            var positions = TrackNodePositions(track);
            minScale = MathF.Min(minScale, SpaceTransform.RigidDeltaScale(positions, localDelta, track.Space.IsActor));
            trackMoves.Add((track, localDelta, positions));
        }

        foreach(var curve in _tl.Curves)
        {
            Vector3 localDelta = delta;
            if(deltaInWorld && curve.Space.IsActor)
            {
                if(_spaces.Resolve(curve.Space) is not { } basis)
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(curve.Space)), true);
                    return false;
                }
                localDelta = basis.ToLocalVector(delta);
            }
            curveMoves.Add((curve, localDelta));
        }

        if(trackMoves.Count == 0 && curveMoves.Count == 0) return false;
        if(minScale < 1f) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
        if(minScale <= 1e-6f) return false;

        if(snapshot) _tl.Snapshot();
        foreach(var (curve, localDelta) in curveMoves) SpaceTransform.TranslateCurve(curve, localDelta * minScale);
        foreach(var (track, localDelta, _) in trackMoves) SpaceTransform.TranslateTrack(track, _tl.Fps, localDelta * minScale);
        if(Selected is { } selected) RefreshNodePose(selected);
        _tl.Touch();
        return true;
    }

    private static Quaternion BasisWorldToLocalRotation(SpaceBasis basis, Quaternion worldDeltaRot)
    {
        var q = Quaternion.Normalize(worldDeltaRot);
        if(basis.IsIdentity) return q;
        var r = Quaternion.Normalize(basis.Rot);
        return Quaternion.Normalize(Quaternion.Inverse(r) * q * r);
    }

    private static Quaternion BasisLocalToWorldRotation(SpaceBasis basis, Quaternion localDeltaRot)
    {
        var q = Quaternion.Normalize(localDeltaRot);
        if(basis.IsIdentity) return q;
        var r = Quaternion.Normalize(basis.Rot);
        return Quaternion.Normalize(r * q * Quaternion.Inverse(r));
    }

    /// <summary>Rigidly rotates all cameras and associated curves in the active track or entire project around their overall center.</summary>
    public bool RotateScope(bool wholeProject, Quaternion deltaRot, bool snapshot = true)
    {
        if(!TryGetScopeCenter(wholeProject, out var pivot, out bool inWorld, out bool missingActor)) return false;
        if(inWorld && missingActor) return false;
        return RotateScope(wholeProject, pivot, deltaRot, inWorld, snapshot);
    }

    /// <summary>Rigidly rotates all cameras and associated curves in the active track or entire project around <paramref name="pivot"/>.</summary>
    public bool RotateScope(bool wholeProject, Vector3 pivot, Quaternion deltaRot, bool inWorld, bool snapshot = true)
    {
        if(!XcpMath.IsFinite(pivot) ||
            !float.IsFinite(deltaRot.X) || !float.IsFinite(deltaRot.Y) ||
            !float.IsFinite(deltaRot.Z) || !float.IsFinite(deltaRot.W) ||
            deltaRot.LengthSquared() < 1e-12f)
            return false;

        var q = Quaternion.Normalize(deltaRot);
        if(q.W < 0f) q = -q;
        if(MathF.Abs(q.W) > 1f - 1e-7f) return false;

        if(!wholeProject)
        {
            var track = _tl.ActiveTrack;
            var linked = ExclusiveFollowCurve(track, out bool sharedCurve);
            bool hasNodes = track.Keys.Count > 0;
            if(!hasNodes && linked == null) return false;

            Vector3 localPivot = pivot;
            Quaternion localRot = q;
            if(inWorld && track.Space.IsActor)
            {
                if(!TryBasis(track, out var basis))
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
                    return false;
                }
                localPivot = basis.ToLocalPoint(pivot);
                localRot = BasisWorldToLocalRotation(basis, q);
            }

            float scale = hasNodes ? SpaceTransform.RigidRotationScale(TrackNodePositions(track), localPivot, localRot, track.Space.IsActor) : 1f;
            if(scale < 1f) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
            if(scale <= 1e-6f) return false;
            var appliedRot = scale >= 1f ? localRot : Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, localRot, scale));

            (Vector3 pivot, Quaternion rot)? curveMove = null;
            if(linked != null)
            {
                if(linked.Space.SameSpace(track.Space))
                {
                    curveMove = (localPivot, appliedRot);
                }
                else if(TryBasis(track, out var tb) && _spaces.Resolve(linked.Space) is { } cb)
                {
                    var worldPivot = tb.ToWorldPoint(localPivot);
                    var worldRot = BasisLocalToWorldRotation(tb, appliedRot);
                    curveMove = (cb.ToLocalPoint(worldPivot), BasisWorldToLocalRotation(cb, worldRot));
                }
            }

            if(snapshot) _tl.Snapshot();
            if(hasNodes) SpaceTransform.RotateTrack(track, _tl.Fps, localPivot, appliedRot);
            if(linked != null && curveMove is { } cm) SpaceTransform.RotateCurve(linked, cm.pivot, cm.rot);
            if(Selected is { } sel && _tl.TrackOf(sel) == track) RefreshNodePose(sel);
            _tl.Touch();
            if(sharedCurve && scale >= 1f) setStatus(I18n.T("space.status_shared_curve_kept"), false);
            return true;
        }

        // Whole project rotation: compute per-track / per-curve local pivots & rotations and apply one unified rigid scale factor.
        var trackMoves = new List<(CamTrack track, Vector3 localPivot, Quaternion localRot)>(_tl.Tracks.Count);
        var curveMoves = new List<(CurveObject curve, Vector3 localPivot, Quaternion localRot)>(_tl.Curves.Count);
        float minScale = 1f;

        foreach(var track in _tl.Tracks)
        {
            if(track.Keys.Count == 0) continue;
            Vector3 localPivot = pivot;
            Quaternion localRot = q;
            if(inWorld && track.Space.IsActor)
            {
                if(!TryBasis(track, out var basis))
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
                    return false;
                }
                localPivot = basis.ToLocalPoint(pivot);
                localRot = BasisWorldToLocalRotation(basis, q);
            }
            var positions = TrackNodePositions(track);
            minScale = MathF.Min(minScale, SpaceTransform.RigidRotationScale(positions, localPivot, localRot, track.Space.IsActor));
            trackMoves.Add((track, localPivot, localRot));
        }

        foreach(var curve in _tl.Curves)
        {
            Vector3 localPivot = pivot;
            Quaternion localRot = q;
            if(inWorld && curve.Space.IsActor)
            {
                if(_spaces.Resolve(curve.Space) is not { } basis)
                {
                    setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(curve.Space)), true);
                    return false;
                }
                localPivot = basis.ToLocalPoint(pivot);
                localRot = BasisWorldToLocalRotation(basis, q);
            }
            curveMoves.Add((curve, localPivot, localRot));
        }

        if(trackMoves.Count == 0 && curveMoves.Count == 0) return false;
        if(minScale < 1f) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
        if(minScale <= 1e-6f) return false;

        if(snapshot) _tl.Snapshot();
        foreach(var (curve, localPivot, localRot) in curveMoves)
        {
            var applied = minScale >= 1f ? localRot : Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, localRot, minScale));
            SpaceTransform.RotateCurve(curve, localPivot, applied);
        }
        foreach(var (track, localPivot, localRot) in trackMoves)
        {
            var applied = minScale >= 1f ? localRot : Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, localRot, minScale));
            SpaceTransform.RotateTrack(track, _tl.Fps, localPivot, applied);
        }
        if(Selected is { } selected) RefreshNodePose(selected);
        _tl.Touch();
        return true;
    }

    /// <summary>Offsets the overall camera center of the active track or entire project to its bound actor's origin.</summary>
    public bool CenterScopeOnActor(bool wholeProject)
    {
        if(!wholeProject)
        {
            var track = _tl.ActiveTrack;
            if(!track.Space.IsActor) return false;
            if(!TryBasis(track, out _))
            {
                setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
                return false;
            }
            if(!TryGetScopeCenter(false, out var center, out _, out _))
            {
                setStatus(I18n.T("space.err_no_cameras"), true);
                return false;
            }
            if(center.LengthSquared() < 1e-10f)
            {
                setStatus(I18n.T("space.status_track_centered", track.Name, CameraComposition.SpaceLabel(track.Space)), false);
                return true;
            }
            if(!TranslateScope(false, -center, deltaInWorld: false, snapshot: true)) return false;
            setStatus(I18n.T("space.status_track_centered", track.Name, CameraComposition.SpaceLabel(track.Space)), false);
            return true;
        }

        var actorTracks = _tl.Tracks.Where(t => t.Space.IsActor).ToList();
        var actorCurves = _tl.Curves.Where(c => c.Space.IsActor).ToList();
        if(actorTracks.Count == 0 && actorCurves.Count == 0) return false;

        // Group actor-bound tracks/curves sharing the same reference space so multi-track shots stay aligned.
        var groups = new List<(CameraSpace space, List<CamTrack> tracks, List<CurveObject> curves)>();
        void AddToGroup(CameraSpace sp, CamTrack? tr, CurveObject? cv)
        {
            var g = groups.FirstOrDefault(x => x.space.SameSpace(sp));
            if(g.space == null)
            {
                g = (sp, [], []);
                groups.Add(g);
            }
            if(tr != null) g.tracks.Add(tr);
            if(cv != null) g.curves.Add(cv);
        }
        foreach(var t in actorTracks) AddToGroup(t.Space, t, null);
        foreach(var c in actorCurves) AddToGroup(c.Space, null, c);

        var plans = new List<(List<CamTrack> tracks, List<CurveObject> curves, Vector3 delta)>();
        bool anyContent = false;
        foreach(var (space, tracks, curves) in groups)
        {
            if(_spaces.Resolve(space) == null)
            {
                setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(space)), true);
                return false;
            }
            var sum = Vector3.Zero;
            int count = 0;
            var allPositions = new List<Vector3>();
            foreach(var t in tracks)
                foreach(var p in TrackNodePositions(t)) { sum += p; count++; allPositions.Add(p); }
            if(count == 0)
            {
                foreach(var c in curves) { sum += SpaceTransform.CurveCenter(c); count++; }
            }
            if(count == 0) continue;
            anyContent = true;
            var delta = -(sum / count);
            if(delta.LengthSquared() < 1e-10f) continue;
            float scale = allPositions.Count > 0 ? SpaceTransform.RigidDeltaScale(allPositions, delta, actorSpace: true) : 1f;
            if(scale <= 1e-6f) continue;
            plans.Add((tracks, curves, delta * scale));
        }

        if(!anyContent)
        {
            setStatus(I18n.T("space.err_no_cameras"), true);
            return false;
        }
        if(plans.Count > 0)
        {
            _tl.Snapshot();
            foreach(var (tracks, curves, delta) in plans)
            {
                foreach(var c in curves) SpaceTransform.TranslateCurve(c, delta);
                foreach(var t in tracks) SpaceTransform.TranslateTrack(t, _tl.Fps, delta);
            }
            if(Selected is { } sel) RefreshNodePose(sel);
            _tl.Touch();
        }
        string label = groups.Count == 1 ? CameraComposition.SpaceLabel(groups[0].space) : I18n.T("space.actor");
        setStatus(I18n.T("space.status_project_centered", label), false);
        return true;
    }

    public void RotateGroup(IReadOnlyList<Keyframe> group, Vector3 center, Quaternion delta)
    {
        foreach(var node in group)
        {
            var track = _tl.TrackOf(node);
            node.Pos = ClampForTrack(track, center + Vector3.Transform(node.Pos - center, delta));
            bool rotate = !RotationLocked(node);
            if(rotate) node.Rot = Quaternion.Normalize(delta * node.Rot);
            WriteNodePose(node, true, rotate, false);
        }
    }

    /// <summary>Rotates a multi-selection around a world-space pivot, mapping each node back to its track's space.</summary>
    public void RotateGroupWorld(IReadOnlyList<Keyframe> group, Vector3 worldCenter, Quaternion worldDelta)
    {
        foreach(var node in group)
        {
            var track = _tl.TrackOf(node);
            if(!TryBasis(track, out var basis)) continue;
            var worldPos = basis.ToWorldPoint(node.Pos);
            var rotatedWorld = worldCenter + Vector3.Transform(worldPos - worldCenter, worldDelta);
            node.Pos = ClampForTrack(track, basis.ToLocalPoint(rotatedWorld));
            bool rotate = !RotationLocked(node);
            if(rotate)
            {
                var worldRot = basis.ToWorldRotation(node.Rot);
                node.Rot = basis.ToLocalRotation(Quaternion.Normalize(worldDelta * worldRot));
            }
            WriteNodePose(node, true, rotate, false);
        }
    }

    /// <summary>All currently multi-selected nodes, with cached poses refreshed from the curves.</summary>
    public System.Collections.Generic.List<Keyframe> SelectedGroup()
    {
        var group = _tl.AllKeys.Where(k => _tl.SelectedNodes.Contains(k.Id)).ToList();
        if(group.Count > 1) foreach(var k in group) RefreshNodePose(k);
        return group;
    }

    public static Vector3 GroupCenter(System.Collections.Generic.IReadOnlyList<Keyframe> group)
        => group.Aggregate(Vector3.Zero, (sum, k) => sum + k.Pos) / Math.Max(1, group.Count);

    public Vector3 GroupWorldCenter(IReadOnlyList<Keyframe> group)
    {
        var sum = Vector3.Zero;
        foreach(var k in group)
        {
            TryBasis(_tl.TrackOf(k), out var basis);
            sum += basis.ToWorldPoint(k.Pos);
        }
        return sum / Math.Max(1, group.Count);
    }

    /// <summary>Translates every node of the group by the same delta in its own space (position only).</summary>
    public void MoveGroup(System.Collections.Generic.IReadOnlyList<Keyframe> group, Vector3 delta)
    {
        if(!XcpMath.IsFinite(delta) || delta == Vector3.Zero) return;
        bool limited = false;
        foreach(var k in group)
        {
            var target = k.Pos + delta;
            var clamped = ClampForTrack(_tl.TrackOf(k), target);
            limited |= clamped != target;
            k.Pos = clamped;
            WriteNodePose(k, true, false, false);
        }
        if(limited) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
    }

    /// <summary>Translates every node of a multi-selection by a world-space delta, mapping each into its track's space.</summary>
    public void MoveGroupWorld(IReadOnlyList<Keyframe> group, Vector3 worldDelta)
    {
        if(!XcpMath.IsFinite(worldDelta) || worldDelta == Vector3.Zero) return;
        bool limited = false;
        foreach(var k in group)
        {
            var track = _tl.TrackOf(k);
            if(!TryBasis(track, out var basis)) continue;
            var target = k.Pos + basis.ToLocalVector(worldDelta);
            var clamped = ClampForTrack(track, target);
            limited |= clamped != target;
            k.Pos = clamped;
            WriteNodePose(k, true, false, false);
        }
        if(limited) setStatus(I18n.T("status.group_limited", $"{NodeRange.MaxRange:0}"), true);
    }

    /// <summary>Deletes the multi-selection, or the primary node when nothing is multi-selected.</summary>
    public void DeleteSelectedNodes()
    {
        var ids = _tl.SelectedNodes.Count > 0 ? _tl.SelectedNodes.ToArray() : Selected != null ? new[] { Selected.Id } : [];
        if(ids.Length == 0) return;
        _tl.DeleteNodes(ids); Selected = null;
        setStatus(I18n.T("status.deleted_nodes", ids.Length), false);
    }

    public ShotCurves? ShotFor(Keyframe node)
    {
        var track = _tl.TrackOf(node);
        if(track == null) return null;
        CurveModel.Ensure(track, _tl.Fps);
        var groups = CurveModel.Groups(track);
        int index = groups.FindIndex(g => g.Contains(node));
        return index < 0 ? null : track.Shots[index];
    }

    public void RefreshNodePose(Keyframe node)
    {
        if(_tl.TrackOf(node)?.Shots.FirstOrDefault(s => s.SeededNodes.Contains(node.Id)) is not { } shot) return;
        var pose = shot.NodePose(node);
        node.Pos = pose.Pos; node.Rot = pose.Rot; node.Fov = pose.Fov;
    }

    public void WriteNodePose(Keyframe node, bool position = true, bool rotation = true, bool fov = true)
    {
        if(ShotFor(node) is not { } shot) return;
        try
        {
            shot.WritePose(node, new XcpFrame(node.Pos, node.Rot, node.Fov), position, rotation, fov, _tl.PathInfluence);
            if(shot.RequestedFrame is int requested) MoveNodeToFrame(node, requested);
            _tl.Touch();
        }
        catch(InvalidOperationException ex) { RefreshNodePose(node); setStatus(ex.Message, true); }
    }

    /// <summary>Moves a node towards <paramref name="frame"/>, staying strictly between its neighbours and on a free frame.</summary>
    public void MoveNodeToFrame(Keyframe node, int frame)
    {
        if(_tl.TrackOf(node) is not { } owner || frame == node.Frame) return;
        int previous = owner.Keys.Where(n => n.Frame < node.Frame).Select(n => n.Frame).DefaultIfEmpty(-1).Max();
        int next = owner.Keys.Where(n => n.Frame > node.Frame).Select(n => n.Frame).DefaultIfEmpty(_tl.Length + 1).Min();
        if(next - previous < 2) return;
        frame = Math.Clamp(frame, previous + 1, next - 1);
        frame = _tl.NearestFreeFrame(frame, node, owner);
        if(frame > previous && frame < next) _tl.MoveKey(node, frame);
        RefreshNodePose(node);
    }

    private Keyframe? MakeKey(CamTrack? track = null)
    {
        // works while previewing too: the previewed (and, when paused, freely adjusted) view is what gets captured
        if(!CameraCapture.TryCapture(_targets, out var s, out var err) || s is null)
        {
            setStatus(err, true);
            return null;
        }

        track ??= _tl.ActiveTrack;
        if(!TryBasis(track, out var basis))
        {
            setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(track.Space)), true);
            return null;
        }

        // Convert world capture into the target track's reference coordinate space.
        var pos = basis.ToLocalPoint(s.WorldPos);
        var rot = basis.ToLocalRotation(s.WorldRot);
        var rebuilt = XcpMath.BrioPlaybackView(pos, rot, basis.Pos, basis.Rot);
        var err2 = XcpMath.MaxAffineDiff(rebuilt, s.View);

        float fov = UseProjectionFov && s.FovProjection > 0.01f ? s.FovProjection : s.FovRender;
        _log.Info($"capture pos={pos} rot={rot} space={track.Space.Mode} target={s.BasePos} fov={fov} selfCheck={err2}");

        if(!XcpMath.IsFinite(pos) || !XcpMath.IsFinite(rot) || !float.IsFinite(fov))
        {
            setStatus(I18n.T("status.capture_nan"), true);
            return null;
        }

        return new Keyframe
        {
            Pos = pos, Rot = rot, Fov = fov, SelfCheckError = err2,
            TargetName = s.TargetName, BasePos = s.BasePos, BaseRot = s.BaseRot,
        };
    }

    public void CaptureAtPlayhead()
    {
        var k = MakeKey();
        if(k is null) return;
        _tl.Snapshot();
        int frame = (int)MathF.Round(_tl.Playhead);
        var existing = _tl.Keys.FirstOrDefault(x => x.Frame == frame);
        if(existing != null)
        {
            CopyPose(k, existing);
            ApplyCapture(existing);
            Selected = existing;
            setStatus(I18n.T("status.capture_replaced", frame), false);
            return;
        }
        k.Frame = frame;
        playback.EnsureLength(k.Frame);
        _tl.AddCapturedNode(k, snapshot: false);
        if(_tl.ActiveTrack.FollowPath != null) ApplyCapture(k);
        Selected = k;
        setStatus(I18n.T("status.capture_added", _tl.ActiveTrack.Name, frame, _tl.Keys.Count), false);
    }

    /// <summary>Existing node under the current playhead for toggling hard cut (null when playhead is on an empty frame).</summary>
    public Keyframe? PlayheadCutTarget() => _tl.ResolvePlayheadCutTarget(Selected);

    /// <summary>Captures the current camera at the playhead as the start of a new shot (hard cut from the previous node).</summary>
    public bool CanToggleCut(Keyframe node) => _tl.TrackOf(node)?.Keys.Any(k => k.Frame < node.Frame) == true;

    public void ToggleNodeCut(Keyframe node)
    {
        if(!CanToggleCut(node)) return;
        bool cut = !node.CutIn;
        _tl.Snapshot();
        if(ShotFor(node) is { } shot) ConstantCuts.Set(shot, node.Id, cut);
        node.CutIn = cut;
        node.CutAuto = false;
        _tl.Touch();
        var owner = _tl.TrackOf(node) ?? _tl.ActiveTrack;
        setStatus(I18n.T(cut ? "status.cut_toggled_on" : "status.cut_toggled_off", owner.Name, node.Frame), false);
    }

    public void CutAtPlayhead()
    {
        int frame = (int)MathF.Round(_tl.Playhead);
        if(!_tl.Keys.Any(x => x.Frame < frame))
        {
            setStatus(I18n.T("status.cut_no_prev"), true);
            return;
        }
        var k = MakeKey();
        if(k is null) return;
        _tl.Snapshot();
        var existing = _tl.Keys.FirstOrDefault(x => x.Frame == frame);
        if(existing != null)
        {
            CopyPose(k, existing);
            k = existing;
        }
        else
        {
            k.Frame = frame;
            playback.EnsureLength(k.Frame);
            _tl.Keys.Add(k);
        }
        k.CutIn = true;
        k.CutAuto = false;
        ApplyCapture(k);
        Selected = k;
        setStatus(I18n.T("status.cut_added", frame), false);
    }

    public Keyframe? CaptureAppend()
    {
        var k = MakeKey();
        if(k is null) return null;
        _tl.Snapshot();
        k.Frame = _tl.Keys.Count == 0 ? (int)MathF.Round(_tl.Playhead) : CamTimeline.TrackLastFrame(_tl.ActiveTrack) + AppendGapFrames;
        playback.EnsureLength(k.Frame);
        _tl.AddCapturedNode(k, snapshot: false);
        if(_tl.ActiveTrack.FollowPath != null) ApplyCapture(k);
        Selected = k;
        _tl.Playhead = k.Frame;
        setStatus(I18n.T("status.append_added", k.Frame, _tl.Keys.Count), false);
        return k;
    }

    /// <summary>Inserts a node at the playhead whose pose is the active track's pose at that frame.</summary>
    public void InsertKeyFromPath()
    {
        var seq = composition.Composer?.SequenceOf(_tl.ActiveTrackIndex);
        if(seq == null) return;
        int frame = (int)MathF.Round(_tl.Playhead);
        var existing = _tl.Keys.FirstOrDefault(x => x.Frame == frame);
        if(existing != null)
        {
            Selected = existing;
            setStatus(I18n.T("status.sample_exists", frame, _tl.Keys.IndexOf(existing) + 1), true);
            return;
        }

        var segment = seq.Segments[seq.SegmentAt(frame)];
        if(!segment.Curves.Intervals.Any(i => frame > i.Start && frame < i.End))
        { setStatus(I18n.T("status.sample_need_between"), true); return; }
        var (s, _) = seq.SampleLocal(frame);
        if(!XcpMath.IsFinite(s.Pos) || !XcpMath.IsFinite(s.Rot) || !float.IsFinite(s.Fov))
        {
            setStatus(I18n.T("status.sample_invalid"), true);
            return;
        }

        try
        {
            Selected = _tl.AddSampledNode(segment.Curves, frame);
            setStatus(I18n.T("status.sample_added", frame), false);
        }
        catch(InvalidOperationException ex) { setStatus(ex.Message, true); }
    }

    public void Recapture(Keyframe target)
    {
        var owner = _tl.TrackOf(target);
        var k = MakeKey(owner);
        if(k is null) return;
        _tl.Snapshot();
        CopyPose(k, target);
        ApplyCapture(target);
        setStatus(I18n.T("status.recaptured", (owner?.Keys.IndexOf(target) ?? 0) + 1), false);
    }

    /// <summary>
    /// Writes a captured camera into a node. On a track with a Follow Path constraint only rotation and FoV come
    /// from the camera: inserted nodes inherit the current path progress and offset; nodes outside the shot
    /// use the automatic endpoint rules. The player camera position is ignored. Values driven by tracking constraints
    /// (rotation, and FoV with Keep Framing) are not written either.
    /// </summary>
    private void ApplyCapture(Keyframe node)
    {
        var track = _tl.TrackOf(node) ?? _tl.ActiveTrack;
        bool following = track.FollowPath != null;
        bool rotation = !track.RotationDriven, fov = !FovLocked(node);
        WriteNodePose(node, !following, rotation, fov);
        if(following || !rotation || !fov) RefreshNodePose(node);
    }

    /// <summary>A tracking constraint drives this node's rotation.</summary>
    public bool RotationLocked(Keyframe node) => _tl.TrackOf(node)?.RotationDriven == true;

    /// <summary>Keep Framing drives the FoV; the track's first node stays editable (it sets the framing size).</summary>
    public bool FovLocked(Keyframe node)
        => _tl.TrackOf(node) is { FovDriven: true } track && track.Keys.Min(k => k.Frame) != node.Frame;

    /// <summary>Node pose as output in world space: transformed by track space with tracking constraints applied.</summary>
    public XcpFrame ConstrainedNodePose(Keyframe node)
    {
        var pose = new XcpFrame(node.Pos, node.Rot, node.Fov);
        var track = _tl.TrackOf(node);
        if(track != null && composition.Composer?.SequenceOf(_tl.Tracks.IndexOf(track)) is { } seq)
        {
            var world = seq.ToWorld(pose);
            return seq.Tracking ? seq.Constrain(world, node.Frame) : world;
        }
        return TryBasis(track, out var basis) ? basis.ToWorld(pose) : pose;
    }

    private static void CopyPose(Keyframe from, Keyframe to)
    {
        to.Pos = from.Pos; to.Rot = from.Rot; to.Fov = from.Fov; to.SelfCheckError = from.SelfCheckError;
        to.TargetName = from.TargetName; to.BasePos = from.BasePos; to.BaseRot = from.BaseRot;
    }

    public void Duplicate(Keyframe k)
    {
        var owner = _tl.TrackOf(k) ?? _tl.ActiveTrack;
        RefreshNodePose(k);
        _tl.Snapshot();
        var c = k.Clone();
        c.Id = Guid.NewGuid();
        c.CutIn = false; c.CutAuto = false; c.LastGap = 0;
        c.Frame = _tl.NearestFreeFrame(k.Frame + AppendGapFrames, null, owner);
        playback.EnsureLength(c.Frame);
        owner.Keys.Add(c);
        _tl.SelectNodes([c.Id]);
        Selected = c;
    }
}
