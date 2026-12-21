using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Plugin.Services;
using XcpCam.BrioInterop;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed record ImportPreview(string Path, IReadOnlyList<XcpFrame> Frames, string? Warning,
    bool HasProject, CamTimeline? Timeline, string Details, bool PaddingRemoved = false);

internal sealed class XcpProjectFiles(EditorSession session, ITargetManager targets, BoneSource bones, BrioBridge brio, IPluginLog log)
{
    public static ImportPreview Read(string path, CancellationToken token)
    {
        var file = XcpFile.Read(path);
        token.ThrowIfCancellationRequested();
        string? warning = file.Warning;
        if(file.Project != null)
        {
            try
            {
                var timeline = ProjectCodec.Decode(file.Project);
                foreach(var track in timeline.Tracks)
                {
                    track.Space.TargetIndex = -1;
                    foreach(var constraint in track.TrackConstraints) constraint.TargetIndex = -1;
                }
                foreach(var curve in timeline.Curves) curve.Space.TargetIndex = -1;
                return new ImportPreview(path, file.Frames, warning, true, timeline,
                    I18n.T("xcp.import.project_details", timeline.Fps, timeline.Length, timeline.Tracks.Count, timeline.AllKeys.Count()));
            }
            catch(InvalidDataException ex) { warning = I18n.T("xcp.import.project_corrupt_warn", ex.Message); }
        }
        return new ImportPreview(path, file.Frames, warning, false, null, "", PaddingRemoved: file.Project != null);
    }

    public static int[] FindCutCandidates(IReadOnlyList<XcpFrame> frames)
    {
        static Vector3 Step(XcpFrame a, XcpFrame b) => new(Vector3.Distance(a.Pos, b.Pos),
            2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a.Rot, b.Rot)), 0, 1)), MathF.Abs(a.Fov - b.Fov));
        var result = new List<int>();
        var previous = Vector3.Zero;
        var current = frames.Count > 1 ? Step(frames[0], frames[1]) : Vector3.Zero;
        for(int frame = 1; frame < frames.Count; frame++)
        {
            var next = frame + 1 < frames.Count ? Step(frames[frame], frames[frame + 1]) : Vector3.Zero;
            var limit = Vector3.Max(new Vector3(0.1f, 0.08f, 0.04f), 8 * Vector3.Max(previous, next));
            if(current.X > limit.X || current.Y > limit.Y || current.Z > limit.Z) result.Add(frame);
            previous = current; current = next;
        }
        return result.ToArray();
    }

    public static ImportPreview Fit(ImportPreview file, int count, Vector3 origin, Quaternion basis, string name,
        (float pos, float angle, float fov) tolerance, HashSet<int> cuts, CancellationToken token)
    {
        var world = new XcpFrame[count];
        for(int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = file.Frames[i];
            world[i] = new XcpFrame(Vector3.Transform(frame.Pos, basis) + origin, Quaternion.Normalize(basis * frame.Rot), frame.Fov);
        }
        var fit = XcpMotionImport.Fit(world, tolerance.pos, tolerance.angle, tolerance.fov, token, cuts);
        return file with { Timeline = fit.Timeline, Details = I18n.T("xcp.fit.details", name, count, fit.NodeCount, fit.CurveKeyCount,
            $"{fit.PositionError:G4}", $"{fit.AngleError:G4}", $"{fit.FovError:G4}") };
    }

    public void Apply(ImportPreview preview)
    {
        var project = preview.Timeline ?? throw new InvalidOperationException(I18n.T("xcp.import.parsing"));
        var playback = session.Playback;
        bool alignFps = playback.Source == PlaybackSource.Vivacity && playback.SourceAvailable && (playback.SyncFps || session.Sync.Bound);
        if(alignFps && project.Fps != brio.TimelineFps)
        {
            project = project.CopyProject();
            project.SetFps(brio.TimelineFps);
        }
        var unresolved = new HashSet<string>();
        foreach(var constraint in project.Tracks.SelectMany(track => track.TrackConstraints))
        {
            var actor = bones.Resolve(constraint);
            if(actor == null || bones.BoneWorld(actor, constraint.Bone, out _) == null)
                unresolved.Add($"{(constraint.TargetName.Length > 0 ? constraint.TargetName : I18n.T("brio.actor_current_gpose"))} / {constraint.Bone}");
        }
        foreach(var space in project.Tracks.Select(t => t.Space).Concat(project.Curves.Select(c => c.Space)).Where(s => s.IsActor))
        {
            if(bones.Resolve(space) == null)
                unresolved.Add(CameraComposition.SpaceLabel(space));
        }
        session.Timeline.ReplaceProject(project);
        session.ImportedProject();
        var message = I18n.T("xcp.import.applied", Path.GetFileName(preview.Path), session.Timeline.Fps, session.Timeline.Length);
        if(playback.LengthFromVivacity) message += I18n.T("xcp.import.vivacity_len_synced", brio.FrameMax);
        if(unresolved.Count > 0) message += I18n.T("xcp.import.unresolved_constraints", string.Join(I18n.T("common.list_sep"), unresolved));
        session.SetStatus(message, unresolved.Count > 0);
    }

    public bool Export(string path, bool embedProject)
    {
        try
        {
            session.RebuildPathIfNeeded();
            if(session.Composition.Composer == null) throw new InvalidOperationException(I18n.T("status.export_need_node"));
            if(!session.Composition.ActiveSpacesAvailable(out var missing))
                throw new InvalidOperationException(I18n.T("space.err_missing_actor", missing));
            if(!CameraCapture.TryGetBase(targets, out var pos, out var rot, out _, out var error))
                throw new InvalidOperationException(I18n.T("status.export_need_target", error));
            var export = session.Composition.ExportComposer(out var warning)!;
            var frames = XcpMath.ToRelative(export.BakeXcp(PathBuilder.Fps), pos, rot);
            XcpFile.Write(path, frames, embedProject ? ProjectCodec.Encode(session.Timeline) : null, pos, rot);
            string cutNote = export.CutFrames.Count > 0 ? I18n.T("status.export_cut_note", export.CutFrames.Count) : "";
            session.SetStatus(I18n.T("status.export_ok", frames.Count, cutNote, path) + (warning.Length > 0 ? " " + warning : ""), warning.Length > 0);
            log.Info($"exported {frames.Count} frames to {path}");
            return true;
        }
        catch(Exception ex)
        {
            session.SetStatus(I18n.T("status.export_failed", ex.Message), true);
            log.Error(ex, "export failed");
            return false;
        }
    }
}
