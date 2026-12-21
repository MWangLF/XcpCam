using System;
using System.Linq;
using Dalamud.Plugin.Services;
using XcpCam.Core;

namespace XcpCam.Application;

internal sealed class CameraComposition(CamTimeline timeline, ITrackTargetSource targets, ICameraSpaceSource spaces, IPluginLog log)
{
    private readonly CamTimeline _tl = timeline;
    private readonly ITrackTargetSource _bones = targets;
    private readonly ICameraSpaceSource _spaces = spaces;
    private readonly PathSettings _settings = new();
    private int? _pathHash;

    public ShotComposer? Composer { get; private set; }

    public void Invalidate() => _pathHash = null;

    public bool RebuildIfNeeded()
    {
        int hash = ComputeHash();
        bool structureChanged = Composer != null && Composer.TrackCount != _tl.Tracks.Count;
        if(hash == _pathHash && !structureChanged) return false;
        _tl.RefreshAutoCuts();
        _pathHash = ComputeHash();
        try
        {
            _tl.SyncSeconds();
            Composer = ShotComposer.Create(_tl, _settings, _bones, _spaces);
            return true;
        }
        catch(Exception ex)
        {
            Composer = null;
            log.Warning(ex, "path build failed");
            return false;
        }
    }

    private int ComputeHash()
    {
        var h = new HashCode();
        h.Add(_tl.Revision);
        h.Add(_tl.Fps);
        h.Add(_tl.Tracks.Count);
        foreach(var t in _tl.Tracks)
        {
            h.Add(t.GetHashCode()); h.Add(t.Muted); h.Add(t.Solo); h.Add(t.Keys.Count);
            h.Add(t.Space.Mode); h.Add(t.Space.TargetName); h.Add(t.Space.FollowRotation);
            foreach(var k in t.Keys)
            { h.Add(k.Id); h.Add(k.Frame); h.Add(k.HoldFrames); h.Add(k.CutIn); }
        }
        return h.ToHashCode();
    }

    /// <summary>
    /// Composer for offline output (.xcp, XAT, bake): tracking constraints use their recorded target
    /// trajectories; constraints without a usable recording fall back to the target's current position.
    /// </summary>
    public ShotComposer? ExportComposer(out string warning)
    {
        warning = "";
        if(Composer == null) return null;
        if(!Composer.Tracking) return Composer;
        int stale = _tl.Tracks.Where(t => t.Keys.Count > 0)
            .Sum(t => t.TrackConstraints.Count(c => c.Enabled && c.RecordingStale(t.Keys.Min(k => k.Frame), CamTimeline.TrackLastFrame(t))));
        if(stale > 0) warning = I18n.T("status.rec_stale_warning", stale);
        return ShotComposer.Create(_tl, _settings, new RecordedTargetSource(_bones), _spaces);
    }

    /// <summary>Verifies that every active track's actor reference space can currently be resolved.</summary>
    public bool ActiveSpacesAvailable(out string missing)
    {
        missing = "";
        if(Composer == null) return true;
        var names = new System.Collections.Generic.HashSet<string>();
        for(int i = 0; i < Composer.TrackCount; i++)
        {
            if(!Composer.IsActive(i) || Composer.SequenceOf(i) is not { } seq) continue;
            if(!seq.TryBasis(out _)) names.Add(SpaceLabel(seq.Space));
            if(seq.FollowCurveSpace is { } fcs && !seq.TryFollowBasis(out _)) names.Add(SpaceLabel(fcs));
        }
        if(names.Count == 0) return true;
        missing = string.Join(I18n.T("common.list_sep"), names);
        return false;
    }

    internal static string SpaceLabel(CameraSpace space) => space.IsWorld ? I18n.T("space.world")
        : string.IsNullOrEmpty(space.TargetName) ? I18n.T("brio.actor_current_gpose") : space.TargetName;
}
