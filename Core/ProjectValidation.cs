using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace XcpCam.Core;

internal static class ProjectValidation
{
    private static void Unique(Guid id, HashSet<Guid> ids) => Require(id != Guid.Empty && ids.Add(id), "core.codec.invalid_id");
    internal static void Validate(CamTimeline.ProjectState state)
    {
        Require(state.Fps is >= 1 and <= 240 && float.IsFinite(state.Playhead) && state.Length > 0 && state.Length < int.MaxValue - 1 &&
            state.Tracks.Count > 0 && (uint)state.ActiveTrackIndex < state.Tracks.Count && state.PathInfluence >= 0, "core.codec.invalid_timeline");
        var objects = new Dictionary<Guid, CurveObject>();
        var ids = new HashSet<Guid>();
        foreach(var curve in state.Curves)
        {
            Unique(curve.Id, ids); objects.Add(curve.Id, curve);
            Require(curve.Space != null && Enum.IsDefined(curve.Space.Mode), "core.codec.invalid_timeline");
            foreach(var spline in curve.Splines)
            {
                Require(spline.Resolution is >= 1 and <= 1024 && spline.Order is >= 2 and <= 64, "core.codec.invalid_spline");
                foreach(var point in spline.Points) Unique(point.Id, ids);
            }
        }
        var nodeIds = new HashSet<Guid>();
        foreach(var track in state.Tracks)
        {
            Require(track.Space != null && Enum.IsDefined(track.Space.Mode) && Enum.IsDefined(track.NodePathInterpolation), "core.codec.invalid_timeline");
            var frames = new HashSet<int>(); var owned = new HashSet<Guid>();
            foreach(var node in track.Keys)
            {
                Unique(node.Id, nodeIds); owned.Add(node.Id);
                Require(node.Frame >= 0 && node.HoldFrames >= 0 && (long)node.Frame + node.HoldFrames < int.MaxValue && frames.Add(node.Frame), "core.codec.invalid_node_frame");
            }
            if(track.FollowPath is { } follow)
            {
                Require(objects.TryGetValue(follow.CurveId, out var target), "core.codec.missing_curve");
                var points = target!.Splines.SelectMany(s => s.Points).Select(p => p.Id).ToHashSet();
                Require(follow.TimeAnchors.Keys.All(points.Contains), "core.codec.missing_anchor_point");
            }
            foreach(var constraint in track.TrackConstraints)
            {
                Unique(constraint.Id, ids);
                Require(constraint.Recorded.Keys.All(f => f >= 0), "core.codec.invalid_recorded_frame");
            }
            foreach(var shot in track.Shots)
            {
                Unique(shot.Id, ids);
                Require(owned.Contains(shot.AnchorNodeId) && shot.SeededNodes.IsSubsetOf(owned) && shot.Start <= shot.End && shot.Offset.Length == 3, "core.codec.invalid_shot_ref");
                Require(shot.HoldRegions.All(h => h.start <= h.end), "core.codec.invalid_hold");
                Complete(shot.Space.Channels);
                Require(shot.Space.Start <= shot.Space.End, "core.codec.invalid_space_range");
                foreach(var curve in shot.Space.Channels.Values.Concat(shot.Offset).Append(shot.PathProgress)) ValidateCurve(curve, owned);
                foreach(var anchor in shot.Space.Anchors.Values) Complete(anchor);
                foreach(var interval in shot.Intervals)
                {
                    Unique(interval.Id, ids);
                    Require(owned.Contains(interval.StartNodeId) && owned.Contains(interval.EndNodeId) &&
                        shot.Space.Anchors.ContainsKey(interval.StartNodeId) && shot.Space.Anchors.ContainsKey(interval.EndNodeId), "core.codec.invalid_interval_ref");
                    ValidateInterval(interval);
                }
                shot.ValidateProjectNodes(owned);
            }
        }
        Require(state.SelectedNodes.All(nodeIds.Contains) && state.SelectedNodes.Distinct().Count() == state.SelectedNodes.Length, "core.codec.invalid_selection");
    }

    internal static void Complete<TEnum,TValue>(Dictionary<TEnum,TValue> map) where TEnum : struct, Enum
    {
        var channels = Enum.GetValues<TEnum>();
        Require(map.Count == channels.Length && channels.All(map.ContainsKey), "core.codec.invalid_channels");
    }
    private static void ValidateCurve(FCurve curve, HashSet<Guid>? owned = null)
    {
        var frames = new HashSet<double>(); var ids = new HashSet<Guid>();
        foreach(var key in curve.Keys)
        {
            Unique(key.Id, ids);
            Require(owned == null || key.NodeId == null || owned.Contains(key.NodeId.Value), "core.codec.missing_key_node");
            Require(double.IsFinite(key.Value) && float.IsFinite(key.Left.X) && float.IsFinite(key.Left.Y) &&
                float.IsFinite(key.Right.X) && float.IsFinite(key.Right.Y), "core.codec.float_overflow");
            Require((key.Subframe == null || key.NodeId == null && Math.Abs(key.Time - key.Frame) <= .5) && frames.Add(key.Time), "core.codec.invalid_key_frame");
        }
    }
    internal static void ValidateInterval(MotionInterval interval)
    {
        Require(interval.End > interval.Start && interval.StartNodeId != interval.EndNodeId && interval.HoldFrames >= 0,
            "core.codec.invalid_interval");
        Complete(interval.Channels);
        Require(!interval.Linked || interval.Channels.Values.Distinct().Count() == 1, "core.codec.unshared_linked");
        foreach(var curve in interval.Channels.Values.Distinct()) ValidateProgressCurve(curve, interval.Start, interval.End);
        if(interval.AutoSnapshot is { } automatic) ValidateProgressTable(automatic);
        Require(interval.Ranges.Keys.All(Enum.IsDefined), "core.codec.invalid_space_channel");
        if(interval.SplitTiming is not { } timing) return;
        Require(interval.SplitCurves != null && interval.SplitHoldFrames >= 0, "core.codec.incomplete_split");
        ValidateProgressTable(interval.SplitCurves!);
        Complete(timing);
        foreach(var slice in timing.Values)
        {
            Require(double.IsFinite(slice.FrameStart) && double.IsFinite(slice.FrameEnd) && slice.FrameStart <= slice.FrameEnd &&
                slice.ValueStart >= 0 && slice.ValueStart <= 1 && slice.ValueSpan > 0 && slice.ValueSpan <= 1, "core.codec.invalid_interval");
            if(slice.Source is not { } source) continue;
            Require(source.Start < source.End && source.HoldFrames >= 0 && slice.FrameStart >= source.Start &&
                slice.FrameEnd <= source.End, "core.codec.invalid_interval");
            ValidateProgressCurve(source.Curve, source.Start, source.End);
        }
    }

    internal static void ValidateProgressTable(Dictionary<CameraChannel, FCurve> table)
    {
        Complete(table);
        foreach(var curve in table.Values.Distinct()) ValidateProgressCurve(curve);
    }

    private static void ValidateProgressCurve(FCurve curve, int? start = null, int? end = null)
    {
        ValidateCurve(curve);
        Require(ProgressCurve.HasUniqueFrames(curve), "core.codec.invalid_key_frame");
        if(start == null || end == null) return;
        Require(curve.Keys.Count >= 2 && curve.Keys[0].Frame == start && curve.Keys[^1].Frame == end &&
            curve.Keys.All(k => k.Frame >= start && k.Frame <= end), "core.codec.invalid_curve_endpoints");
    }

    private static void Require(bool ok, string reasonKey)
    { if(!ok) throw new InvalidDataException(I18n.T(reasonKey)); }
}
