using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed class CameraNodeEditor(CamTimeline _tl, CameraComposition composition, EditorPlayback playback,
    ITargetManager _targets, IPluginLog _log, Action<string, bool> setStatus)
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

    public void RotateGroup(IReadOnlyList<Keyframe> group, Vector3 center, Quaternion delta)
    {
        foreach(var node in group)
        {
            node.Pos = NodeRange.ClampWorld(center + Vector3.Transform(node.Pos - center, delta));
            bool rotate = !RotationLocked(node);
            if(rotate) node.Rot = Quaternion.Normalize(delta * node.Rot);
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

    /// <summary>Translates every node of the group by the same target-relative delta (position only).</summary>
    public void MoveGroup(System.Collections.Generic.IReadOnlyList<Keyframe> group, Vector3 delta)
    {
        if(!XcpMath.IsFinite(delta) || delta == Vector3.Zero) return;
        bool limited = false;
        foreach(var k in group)
        {
            var target = k.Pos + delta;
            var clamped = NodeRange.ClampWorld(target);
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

    private Keyframe? MakeKey()
    {
        // works while previewing too: the previewed (and, when paused, freely adjusted) view is what gets captured
        if(!CameraCapture.TryCapture(_targets, out var s, out var err) || s is null)
        {
            setStatus(err, true);
            return null;
        }

        // nodes are stored in world coordinates; the self check rebuilds the view with an identity base
        var pos = s.WorldPos; var rot = Quaternion.Normalize(s.WorldRot);
        var rebuilt = XcpMath.BrioPlaybackView(pos, rot, Vector3.Zero, Quaternion.Identity);
        var err2 = XcpMath.MaxAffineDiff(rebuilt, s.View);

        float fov = UseProjectionFov && s.FovProjection > 0.01f ? s.FovProjection : s.FovRender;
        _log.Info($"capture world={pos} rot={rot} target={s.BasePos} fov={fov} selfCheck={err2}");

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

    /// <summary>Captures the current camera at the playhead as the start of a new shot (hard cut from the previous node).</summary>
    public bool CanToggleCut(Keyframe node) => _tl.TrackOf(node)?.Keys.Any(k => k.Frame < node.Frame) == true;

    public void ToggleNodeCut(Keyframe node)
    {
        bool cut = !node.CutIn;
        _tl.Snapshot();
        if(ShotFor(node) is { } shot) ConstantCuts.Set(shot, node.Id, cut);
        node.CutIn = cut;
        node.CutAuto = false;
        _tl.Touch();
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
        var (s, _) = seq.Sample(frame);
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
        var k = MakeKey();
        if(k is null) return;
        _tl.Snapshot();
        CopyPose(k, target);
        ApplyCapture(target);
        var owner = _tl.TrackOf(target);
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

    /// <summary>Node pose as output: with the tracking constraints of its track applied.</summary>
    public XcpFrame ConstrainedNodePose(Keyframe node)
    {
        var pose = new XcpFrame(node.Pos, node.Rot, node.Fov);
        var track = _tl.TrackOf(node);
        return track != null && composition.Composer?.SequenceOf(_tl.Tracks.IndexOf(track)) is { Tracking: true } seq ? seq.Constrain(pose, node.Frame) : pose;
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
