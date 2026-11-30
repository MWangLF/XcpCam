using System;
using System.Linq;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed class TrajectoryRecorder(CamTimeline _tl, ITrackTargetSource _bones, EditorPlayback playback,
    Action<string, bool> setStatus, Action<Action> tryAction)
{
    public bool IsRecording => _recording != null;

    public void AbortOnGposeExit()
    {
        if(_recording == null) return;
        _recording = null;
        setStatus(I18n.T("status.left_gpose_rec_aborted"), true);
    }

    private sealed class Recording
    {
        public required System.Collections.Generic.List<TrackConstraint> Constraints;
        public int Start, End, LastFrame = -1, Ticks;
    }
    private Recording? _recording;

    /// <summary>Plays the bound source over the active track's frames and records every constraint's bone each tick.</summary>
    public void StartRecording(System.Collections.Generic.IReadOnlyList<TrackConstraint> constraints)
    {
        var track = _tl.ActiveTrack;
        if(_recording != null || constraints.Count == 0) return;
        if(track.Keys.Count == 0) { setStatus(I18n.T("status.rec_no_keys"), true); return; }
        if(!playback.SourceAvailable) { setStatus(I18n.T("status.rec_need_source", playback.SourceName), true); return; }
        int start = track.Keys.Min(k => k.Frame), end = CamTimeline.TrackLastFrame(track);
        _tl.Snapshot();
        foreach(var c in constraints) { c.Recorded.Clear(); c.RecordedFor = c.TargetKey; }
        _recording = new Recording { Constraints = constraints.ToList(), Start = start, End = end };
        try
        {
            _tl.Playhead = start;
            playback.SetSourcePlaying(true);
            setStatus(I18n.T("status.rec_started", start, end), false);
        }
        catch(Exception ex)
        {
            _recording = null;
            setStatus(I18n.T("status.rec_start_failed", ex.Message), true);
        }
    }

    public void TickRecording()
    {
        if(_recording is not { } r) return;
        r.Ticks++;
        int frame = (int)MathF.Round(_tl.Playhead);
        // looped back to the start: the range is done
        if(r.LastFrame >= 0 && frame < r.LastFrame - 1) { StopRecording(); return; }
        if(frame >= r.Start && frame <= r.End)
            foreach(var c in r.Constraints)
                if(_bones.Position(c, frame) is { } p) c.Recorded[frame] = p;
        r.LastFrame = Math.Max(r.LastFrame, frame);
        if(frame >= r.End || !playback.SourcePlaying && r.Ticks > 10) StopRecording();
    }

    public void StopRecording()
    {
        if(_recording is not { } r) return;
        _recording = null;
        if(playback.SourcePlaying) tryAction(() => playback.SetSourcePlaying(false));
        int covered = r.Constraints.Count == 0 ? 0 : r.Constraints.Min(c => c.Recorded.Count);
        bool complete = r.Constraints.All(c => !c.RecordingStale(r.Start, r.End));
        _tl.Touch();
        setStatus(complete ? I18n.T("status.rec_complete", r.Constraints.Count, covered, r.Start, r.End)
            : I18n.T("status.rec_incomplete", r.Start, r.End, covered), !complete);
    }
}
