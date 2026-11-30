using System;
using System.Collections;
using System.Reflection;

namespace XcpCam.BrioInterop;

internal static class BrioTransaction
{
    internal static void Run(Action apply, Action restore)
    {
        try { apply(); }
        catch(Exception failure)
        {
            try { restore(); }
            catch(Exception rollbackFailure)
            {
                throw new AggregateException("Brio operation and rollback both failed.", failure, rollbackFailure);
            }
            throw;
        }
    }
}

internal sealed class BrioBakeUndo<T>(Func<T, bool> isLive, Action<T> restore) where T : class
{
    private T? _undo;

    internal bool CanUndo => LiveUndo() != null;

    internal void Bake(T before, Action apply)
    {
        BrioTransaction.Run(apply, () => restore(before));
        _undo = before;
    }

    internal T? Undo(Func<T, T> captureCurrent)
    {
        var beforeBake = LiveUndo();
        if(beforeBake == null) return null;

        var beforeUndo = captureCurrent(beforeBake);
        BrioTransaction.Run(() => restore(beforeBake), () => restore(beforeUndo));
        _undo = null;
        return beforeBake;
    }

    private T? LiveUndo()
    {
        if(_undo != null && !isLive(_undo)) _undo = null;
        return _undo;
    }
}

internal static class BrioTrackKeys
{
    private static readonly MethodInfo CloneKey = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static IList Copy(IList source)
    {
        // Brio's TrackKeyframe fields are all values (including Id and the optional channel structs).
        // Cloning the object preserves its Id and metadata while isolating in-place merges.
        var copy = (IList)Activator.CreateInstance(source.GetType())!;
        foreach(var key in source)
            copy.Add(CloneKey.Invoke(key, null));
        return copy;
    }
}

internal interface IBrioCutscenePlayer
{
    object? CameraPath { get; set; }
    bool Loop { get; set; }
    bool FovEnabled { get; set; }
    bool IsRunning { get; }
    void Start();
    void Stop();
}

internal enum CutsceneOwnership { Unbound, Disconnected, Replaced, Owned }

internal sealed class BrioCutsceneBinding(Func<IBrioCutscenePlayer?> getLivePlayer)
{
    private sealed record LoadedPath(IBrioCutscenePlayer Player, object Path);
    private LoadedPath? _owned;
    internal bool Bound => _owned != null;

    internal CutsceneOwnership Ownership
    {
        get
        {
            if(_owned == null) return CutsceneOwnership.Unbound;
            var live = getLivePlayer();
            if(live == null) return CutsceneOwnership.Disconnected;
            return Matches(live, live.CameraPath) ? CutsceneOwnership.Owned : CutsceneOwnership.Replaced;
        }
    }

    // The caller captures the previous path before preparing the new XCP. Both identities must
    // still match at installation, and a rebind must still own the previous path.
    internal bool TryInstall(IBrioCutscenePlayer player, object? previous, object next, bool rebind)
    {
        if(rebind != Bound || !IsCurrent(player, previous) || (rebind && !Matches(player, previous))) return false;

        bool loop = player.Loop;
        bool fov = player.FovEnabled;
        BrioTransaction.Run(() =>
        {
            player.Loop = false;
            player.FovEnabled = true;
            player.CameraPath = next;
            if(!IsCurrent(player, next)) throw new InvalidOperationException("Brio's XAT camera path changed during binding.");
            // Stop the existing playback only for an owned rebind, after the replacement is ready.
            if(rebind && player.IsRunning) player.Stop();
        }, () =>
        {
            if(!ReferenceEquals(player, getLivePlayer())) return;
            if(ReferenceEquals(player.CameraPath, next)) player.CameraPath = previous;
            if(!ReferenceEquals(player.CameraPath, previous)) return;
            if(player.Loop != loop) player.Loop = loop;
            if(player.FovEnabled != fov) player.FovEnabled = fov;
        });
        _owned = new LoadedPath(player, next);
        return true;
    }

    internal bool Restart()
    {
        if(Ownership != CutsceneOwnership.Owned || _owned is not { } owned) return false;
        if(owned.Player.IsRunning)
        {
            owned.Player.Stop();
            if(!ReferenceEquals(_owned, owned) || !IsCurrent(owned.Player, owned.Path)) return false;
        }
        owned.Player.Start();
        return true;
    }

    internal void Stop()
    {
        if(OwnedPlayer() is { IsRunning: true } player) player.Stop();
    }

    internal void Forget() => _owned = null;

    internal void Unbind()
    {
        try { Stop(); }
        finally { Forget(); }
    }

    private IBrioCutscenePlayer? OwnedPlayer() => Ownership == CutsceneOwnership.Owned ? _owned?.Player : null;

    private bool Matches(IBrioCutscenePlayer player, object? path) =>
        _owned != null && ReferenceEquals(_owned.Player, player) && ReferenceEquals(_owned.Path, path);

    private bool IsCurrent(IBrioCutscenePlayer player, object? path) =>
        ReferenceEquals(player, getLivePlayer()) && ReferenceEquals(player.CameraPath, path);
}
