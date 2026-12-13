using System;
using System.Collections.Generic;
using System.Linq;
using XcpCam.Core;

namespace XcpCam.Tests;

internal static class RenderPhysicsTests
{
    public static void Run(Action<bool, string> check)
    {
        var native = new RenderSchedule(0, 600, 60, 60, 2);
        check(native.PhysicsTenths == 0 && native.Rate == 120 && !native.PhysicsDue(1), "Physics: opt-out keeps the existing grid");
        foreach(var (fps, multiplier, target) in new[] { (60, 2, 600), (60, 1, 605), (24, 1, 600), (30, 2, 2400), (60, 4, 300), (120, 1, 10) })
        {
            var plan = new RenderSchedule(0, 600, 60, fps, multiplier, target);
            var baseline = new RenderSchedule(0, 600, 60, fps, multiplier);
            int permitted = 0;
            bool valid = !plan.PhysicsDue(plan.FirstStep) && plan.Rate * 10 >= target && plan.Count == baseline.Count;
            for(int step = 1; step <= 10 * plan.Rate; step++)
            {
                if(plan.PhysicsDue(step)) permitted++;
                valid &= permitted == (long)step * target / (10 * plan.Rate);
                if(plan.IsOutput(step))
                {
                    int i = step / plan.StepsPerFrame;
                    valid &= plan.ProjectFrame(step) == baseline.ProjectFrame(i * baseline.StepsPerFrame);
                }
            }
            check(valid && permitted == target && plan.Timestamp(plan.Count) == 10 * TimeSpan.TicksPerSecond,
                $"Physics: {target / 10.0} Hz on {fps} fps {multiplier}x, exact cadence and video timing");
        }
        var staggered = new RenderSchedule(17, 200, 25, 24, 1, 605);
        int ticks = 0;
        bool aligned = true;
        for(int step = staggered.FirstStep; step <= staggered.StepsPerFrame * 100; step++)
        {
            if(staggered.PhysicsDue(step)) ticks++;
            decimal t = Math.Max(0, 17m / 25 + (decimal)step / staggered.Rate);
            aligned &= ticks == decimal.Floor(t * 60.5m);
        }
        check(aligned, "Physics: nonzero start preserves absolute phase across pre-roll");
        foreach(int invalid in new[] { -1, 1, 9, 2401 })
        {
            bool refused = false;
            try { _ = new RenderSchedule(0, 30, 30, 60, 1, invalid); }
            catch(ArgumentOutOfRangeException) { refused = true; }
            check(refused, $"Physics: reject invalid rate {invalid}/10");
        }

        static bool Fails(Action operation)
        {
            try { operation(); return false; } catch(InvalidOperationException) { return true; }
        }
        foreach(bool initial in new[] { false, true })
        {
            bool enabled = initial;
            var calls = new List<bool>();
            var lease = new PhysicsFixLease(() => enabled, value => { calls.Add(value); enabled = value; });
            lease.Suspend();
            bool off = !enabled;
            lease.Check();
            lease.Dispose();
            lease.Dispose();
            check(off && enabled == initial && calls.SequenceEqual(initial ? new[] { false, true } : Array.Empty<bool>()),
                $"Physics fix: initial={initial}, suspend and restore exactly once");
        }
        bool state = true;
        var partial = new PhysicsFixLease(() => state, value => { state = value; if(!value) throw new InvalidOperationException(); });
        bool failed = Fails(partial.Suspend);
        partial.Dispose();
        check(failed && state, "Physics fix: undo a partially successful disable");
        int writes = 0;
        var refusedOff = new PhysicsFixLease(() => true, _ => writes++);
        failed = Fails(refusedOff.Suspend);
        refusedOff.Dispose();
        check(failed && writes == 1, "Physics fix: verify actual disable and never double-enable");
        var changed = new PhysicsFixLease(() => state, value => { state = value; writes++; });
        changed.Suspend();
        state = true;
        failed = Fails(changed.Check);
        changed.Dispose();
        check(failed && state && writes == 2, "Physics fix: respect manual re-enable");
        bool? live = true;
        var replaced = new PhysicsFixLease(() => live, value => live = value);
        replaced.Suspend();
        live = null;
        check(Fails(replaced.Check) && Fails(replaced.Dispose) && live == null, "Physics fix: refuse a replacement instance");
        state = true;
        var cancelled = new PhysicsFixLease(() => state, value => state = value);
        try { using(cancelled) { cancelled.Suspend(); throw new OperationCanceledException(); } }
        catch(OperationCanceledException) { }
        check(state, "Physics fix: restore on cancellation");
    }
}
