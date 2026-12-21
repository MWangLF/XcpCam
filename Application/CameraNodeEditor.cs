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

    /// <summary>Switches one track's base coordinate space (and its exclusive Follow Path curve, if any).</summary>
    public bool SwitchTrackSpace(CamTrack track, CameraSpace target, bool preserveWorld)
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

        CurveObject? linkedCurve = null;
        bool sharedCurve = false;
        SpaceBasis oldCurveBasis = SpaceBasis.Identity;
        bool convertCurve = false;
        if(track.FollowPath is { } fp && _tl.Curves.FirstOrDefault(c => c.Id == fp.CurveId) is { } curve)
        {
            if(_tl.Tracks.Count(t => t.FollowPath?.CurveId == curve.Id) == 1)
            {
                linkedCurve = curve;
                convertCurve = NeedsConvert(curve.Space, target, preserveWorld);
                if(convertCurve)
                {
                    if(_spaces.Resolve(curve.Space) is not { } cb)
                    {
                        setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(curve.Space)), true);
                        return false;
                    }
                    oldCurveBasis = cb;
                }
            }
            else sharedCurve = true;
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
        string msg = convert
            ? I18n.T("space.status_track_converted", track.Name, label)
            : I18n.T("space.status_track_applied", track.Name, label);
        if(sharedCurve) msg += " " + I18n.T("space.status_shared_curve_kept");
        setStatus(msg, false);
        return true;
    }

    /// <summary>Switches every track and curve object in the project to the same base coordinate space.</summary>
    public bool SwitchProjectSpace(CameraSpace target, bool preserveWorld)
    {
        if(_tl.Tracks.All(t => t.Space.SameSpace(target)) && _tl.Curves.All(c => c.Space.SameSpace(target)))
            return true;

        if(_spaces.Resolve(target) is not { } newBasis)
        {
            setStatus(I18n.T("space.err_missing_actor", CameraComposition.SpaceLabel(target)), true);
            return false;
        }

        var trackPlans = new List<(CamTrack track, bool convert, SpaceBasis oldBasis)>(_tl.Tracks.Count);
        foreach(var track in _tl.Tracks)
        {
            if(track.Space.SameSpace(target)) continue;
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
                if(_spaces.Resolve(curve.Space) is not { } resolved)
                {
                    setStatus(I18n.T("space.err_missing_old_actor", CameraComposition.SpaceLabel(curve.Space)), true);
                    return false;
                }
                oldBasis = resolved;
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
        setStatus(I18n.T(anyApplied ? "space.status_project_applied" : "space.status_project_converted", label), false);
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
