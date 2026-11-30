using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using XcpCam.BrioInterop;

namespace XcpCam.Tests;

public static class BrioIntegrationTests
{
    public static void Run(Action<bool, string> check)
    {
        void Check(bool ok, string name) => check(ok, "brio: " + name);
        BakeUndo(Check);
        CutsceneOwnershipChecks(Check);
    }

    private static void BakeUndo(Action<bool, string> check)
    {
        var original = new TrackKey { Frame = 4, Position = Vector3.One, Handle = new(0.2f, 0.3f), Step = true };
        var second = new TrackKey { Frame = 9 };
        var state = new BakeState(new object(), new List<TrackKey> { original, second }, 12, false, false);
        bool failRestore = false;

        BakeState Capture() => state with { Keys = BrioTrackKeys.Copy(state.Keys) };
        void Restore(BakeState snapshot)
        {
            state = state with { Keys = BrioTrackKeys.Copy(snapshot.Keys) };
            if(failRestore)
            {
                failRestore = false;
                throw new InvalidOperationException("injected restore fault after replacing keys");
            }
            state = snapshot with { Keys = state.Keys };
        }
        TrackKey First() => (TrackKey)state.Keys[0]!;
        var undo = new BrioBakeUndo<BakeState>(snapshot => ReferenceEquals(state.Target, snapshot.Target), Restore);
        var beforeBake = Capture();

        check(Fails(() => undo.Bake(beforeBake, () =>
        {
            First().Position = Vector3.Zero;
            throw new InvalidOperationException("injected failure after same-frame merge");
        })) && !undo.CanUndo && First().Position == Vector3.One && !ReferenceEquals(First(), original),
            "failed initial bake restores same-frame key values and creates no undo");

        undo.Bake(beforeBake, () =>
        {
            First().Position = new Vector3(7);
            First().Step = false;
            state = state with { FrameMax = 40, DelimitAngle = true, InTimeline = true };
        });
        bool HasSuccessfulBake() => First().Position == new Vector3(7) && !First().Step
            && state.FrameMax == 40 && state.DelimitAngle && state.InTimeline;

        check(Fails(() => undo.Bake(Capture(), () =>
        {
            First().Position = new Vector3(99);
            state = state with { FrameMax = 99, DelimitAngle = false, InTimeline = false };
            throw new InvalidOperationException("injected late bake failure");
        })) && undo.CanUndo && HasSuccessfulBake(), "failed retry restores all values and retains the previous undo");

        failRestore = true;
        check(Fails(() => undo.Undo(_ => Capture())) && undo.CanUndo && HasSuccessfulBake(),
            "partial Undo failure rolls back and keeps the undo available");

        var restored = undo.Undo(_ => Capture());
        check(ReferenceEquals(restored, beforeBake) && !undo.CanUndo && state.Keys.Count == 2
            && First().Id == original.Id && First().Frame == 4 && First().Position == Vector3.One
            && First().Handle == original.Handle && First().Step && ((TrackKey)state.Keys[1]!).Id == second.Id
            && state.FrameMax == 12 && !state.DelimitAngle && !state.InTimeline,
            "Undo restores ordered key objects with IDs and metadata, frame limit, pitch option and membership");

        First().Position = new Vector3(8);
        check(((TrackKey)beforeBake.Keys[0]!).Position == Vector3.One,
            "restored keys are isolated from the saved key objects");

        undo.Bake(Capture(), () => First().Position = new Vector3(11));
        state = state with { Target = new object() };
        check(undo.Undo(_ => Capture()) == null && !undo.CanUndo && First().Position == new Vector3(11),
            "target replacement invalidates Undo without writing to the new target");
    }

    private static void CutsceneOwnershipChecks(Action<bool, string> check)
    {
        var manual = new TestPath("manual.xcp");
        var syncFile = new TestPath("sync.xcp");
        var player = new TestPlayer { CameraPath = manual, IsRunning = true, Loop = true, FovEnabled = false };
        IBrioCutscenePlayer? live = player;
        var binding = new BrioCutsceneBinding(() => live);

        player.FailNextAssignment = true;
        check(Fails(() => binding.TryInstall(player, manual, syncFile, rebind: false))
            && !binding.Bound && ReferenceEquals(player.CameraPath, manual) && player.Loop && !player.FovEnabled
            && player.IsRunning && player.Stops == 0, "partial Bind restores the previous manual path and settings");

        var arrivedDuringBind = new TestPath("new-manual.xcp");
        player.CameraPath = arrivedDuringBind;
        check(!binding.TryInstall(player, manual, syncFile, rebind: false) && player.Stops == 0
            && ReferenceEquals(player.CameraPath, arrivedDuringBind), "fresh Bind rechecks the path after preparation");

        check(binding.TryInstall(player, arrivedDuringBind, syncFile, rebind: false)
            && binding.Ownership == CutsceneOwnership.Owned && !player.Loop && player.FovEnabled && player.Stops == 0,
            "explicit Bind owns the exact installed path without stopping existing manual playback");

        var refreshed = new TestPath("sync.xcp");
        player.FailNextAssignment = true;
        check(Fails(() => binding.TryInstall(player, syncFile, refreshed, rebind: true))
            && binding.Ownership == CutsceneOwnership.Owned && ReferenceEquals(player.CameraPath, syncFile)
            && player.IsRunning && player.Stops == 0, "failed Refresh preserves the old path, ownership and playback");

        check(binding.TryInstall(player, syncFile, refreshed, rebind: true) && player.Stops == 1
            && binding.Restart() && player.Starts == 1 && ReferenceEquals(player.LastStartedPath, refreshed),
            "owned Refresh stops playback and the next start uses the new path");

        var equalManualFile = new TestPath("sync.xcp");
        player.CameraPath = equalManualFile;
        binding.Stop();
        check(binding.Ownership == CutsceneOwnership.Replaced && !binding.Restart()
            && !binding.TryInstall(player, equalManualFile, syncFile, rebind: true) && player.Starts == 1
            && player.IsRunning && player.Stops == 1, "a new object for the same filename defeats stale start, stop and rebind");
        binding.Unbind();
        check(!binding.Bound && ReferenceEquals(player.CameraPath, equalManualFile) && player.Stops == 1,
            "stale Unbind keeps the manual path and playback intact");

        check(binding.TryInstall(player, equalManualFile, syncFile, rebind: false), "can explicitly bind again after losing ownership");
        live = null;
        binding.Stop();
        check(binding.Ownership == CutsceneOwnership.Disconnected && !binding.Restart() && player.Stops == 1,
            "disconnect cannot operate on the cached player");
        var reloaded = new TestPlayer { CameraPath = syncFile, IsRunning = true };
        live = reloaded;
        check(binding.Ownership == CutsceneOwnership.Replaced && !binding.Restart()
            && !binding.TryInstall(reloaded, syncFile, refreshed, rebind: true),
            "a reloaded player cannot inherit ownership even if its path reference matches");
        binding.Unbind();
        check(!binding.Bound && player.Stops == 1 && reloaded.Stops == 0 && reloaded.Starts == 0,
            "Unbind across reload touches neither player");

        check(binding.TryInstall(reloaded, syncFile, refreshed, rebind: false), "can explicitly bind to the reloaded player");
        binding.Unbind();
        check(!binding.Bound && reloaded.Stops == 1 && ReferenceEquals(reloaded.CameraPath, refreshed),
            "owned Unbind stops playback and leaves the installed path available in Brio");
    }

    private static bool Fails(Action action)
    {
        try { action(); return false; }
        catch(InvalidOperationException) { return true; }
    }

    private sealed class TrackKey
    {
        public Guid Id { get; } = Guid.NewGuid();
        public int Frame { get; init; }
        public Vector3 Position { get; set; }
        public Vector2 Handle { get; init; }
        public bool Step { get; set; }
    }

    private sealed record BakeState(object Target, IList Keys, int FrameMax, bool DelimitAngle, bool InTimeline);
    private sealed record TestPath(string Filename);

    private sealed class TestPlayer : IBrioCutscenePlayer
    {
        private object? _path;
        public bool FailNextAssignment;
        public int Starts;
        public int Stops;
        public object? LastStartedPath { get; private set; }
        public bool Loop { get; set; }
        public bool FovEnabled { get; set; }
        public bool IsRunning { get; set; }
        public object? CameraPath
        {
            get => _path;
            set
            {
                _path = value;
                if(!FailNextAssignment) return;
                FailNextAssignment = false;
                throw new InvalidOperationException("injected assignment failure after storing path");
            }
        }
        public void Start()
        {
            Starts++;
            LastStartedPath = CameraPath;
            IsRunning = true;
        }

        public void Stop() { Stops++; IsRunning = false; }
    }
}
