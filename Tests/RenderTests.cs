using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using XcpCam.Core;
using XcpCam.Rendering;

namespace XcpCam.Tests;

internal static class RenderTests
{
    public static void Run(Action<bool, string> check)
    {
        foreach(var (start, end, project, fps) in new[] { (0, 300, 30, 60), (17, 617, 60, 24), (51, 84, 25, 30), (1, 2, 120, 24) })
        {
            var plan = new RenderSchedule(start, end, project, fps);
            var cursor = new RenderCursor(plan);
            bool valid = plan.Seconds(cursor.Step) == 0;
            double time = 0;
            long ticks = 0;
            while(!cursor.Done)
            {
                float step = cursor.ExpectedDelta;
                time += step;
                valid &= step >= 0 && step <= 1f / 60 + 1e-6 && Math.Abs(time - plan.Seconds(cursor.Step)) < 1e-5;
                cursor.Observe(step);
                if(!cursor.WaitingForImage) continue;
                int index = cursor.Written;
                double frame = plan.ProjectFrame(cursor.Step);
                for(int i = 0; i < index % 13; i++) cursor.Observe(0);
                valid &= cursor.WaitingForImage && cursor.Written == index && frame == plan.ProjectFrame(cursor.Step)
                    && Math.Abs(frame - (start + (double)index * project / fps)) < 1e-7 && frame < end;
                long duration = plan.Timestamp(index + 1) - plan.Timestamp(index);
                valid &= duration > 0 && ticks == plan.Timestamp(index);
                ticks += duration;
                cursor.Commit(index);
            }
            check(valid && cursor.Written == Math.Ceiling((end - start) * (double)fps / project) && ticks == plan.Timestamp(cursor.Written),
                $"Render: {project} -> {fps}, [{start},{end}) exact pre-roll, samples, stalls and timestamps");
        }
        foreach(int multiplier in new[] { 1, 2, 4 })
        foreach(var (start, end, project, fps) in new[] { (0, 717, 60, 60), (17, 317, 30, 60), (5, 83, 25, 24), (6, 87, 60, 30), (1, 2, 30, 120) })
        {
            var original = new RenderSchedule(start, end, project, fps);
            var plan = new RenderSchedule(start, end, project, fps, multiplier);
            var cursor = new RenderCursor(plan);
            bool ok = plan.Rate == original.Rate * multiplier && plan.Count == original.Count && plan.Seconds(plan.FirstStep) == 0;
            int lastOutput = -plan.StepsPerFrame;
            double elapsed = 0;
            while(!cursor.Done)
            {
                int step = cursor.Step;
                float dt = cursor.ExpectedDelta;
                elapsed += dt;
                ok &= (step == plan.FirstStep ? dt == 0 : dt > 0) && dt <= 1f / plan.Rate + 1e-7f;
                ok &= Math.Abs(elapsed - plan.Seconds(step)) < 1e-5;
                cursor.Observe(dt);
                if(!cursor.WaitingForImage) continue;
                int index = cursor.Written;
                cursor.Observe(0);
                ok &= cursor.ExpectedDelta == 0 && cursor.Step == step && step - lastOutput == plan.StepsPerFrame;
                ok &= plan.ProjectFrame(step) == original.ProjectFrame(index * original.StepsPerFrame)
                    && plan.Timestamp(index) == original.Timestamp(index);
                lastOutput = step;
                cursor.Commit(index);
            }
            check(ok && cursor.Written == original.Count && plan.Timestamp(cursor.Written) == original.Timestamp(original.Count),
                $"Substeps: {multiplier}x at {fps} fps, {plan.Rate} Hz preserves output times, pre-roll and holds");
        }
        var test = new RenderSchedule(0, 300, 30, 60);
        check(test.Count == 600 && test.Timestamp(600) == 100_000_000 && test.ProjectFrame(599) == 299.5, "Render: ten seconds, no extra endpoint");
        var pending = new RenderCursor(test);
        pending.Observe(0);
        static bool Refused(Action action)
        {
            try { action(); return false; } catch(InvalidOperationException) { return true; }
        }
        check(Refused(() => pending.Observe(0.001f)) && Refused(() => pending.Commit(1)) && pending.Written == 0,
            "Render: reject time drift and mismatched readback");
        pending.Commit(0);
        check(Refused(() => pending.Commit(0)) && Refused(() => pending.Observe(3)) && Refused(() => pending.Observe(float.NaN)),
            "Render: reject duplicate frame and real-time catch-up");
        var black = new VideoFrame(2, 2, 12, [0,0,0,255,0,0,0,255,1,2,3,4,0,0,0,255,0,0,0,255]);
        check(black.IsBlack() && !Pattern(0).IsBlack(), "Render: identify missing black readbacks ignoring alpha and padding");
        var rgba = new VideoFrame(2, 2, 12, [1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20]);
        rgba.Normalize(28);
        rgba.Normalize(87);
        check(rgba.Pixels.AsSpan().SequenceEqual(new byte[] {3,2,1,4,7,6,5,8,9,10,11,12,15,14,13,16,19,18,17,20})
            && Refused(() => rgba.Normalize(10)), "Render: swizzle RGBA in place, preserve padding and reject unknown formats");
        // The live viewport reports DXGI 24. Cover every 10-bit value and all four alpha levels.
        const int pitch = 1024 * 4 + 64;
        var packed = new VideoFrame(1024, 2, pitch, new byte[pitch + 4096]);
        Array.Fill(packed.Pixels, (byte)0x5a, 4096, 64);
        for(int x = 0; x < 1024; x++)
        {
            uint value = (uint)x | ((1023u - (uint)x) << 10) | ((uint)(x % 4) << 30);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packed.Pixels.AsSpan(x * 4), value);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packed.Pixels.AsSpan(pitch + x * 4), (uint)x << 20);
        }
        packed.Normalize(24);
        bool correct = true;
        for(int x = 0; x < 1024; x++)
        {
            int v = (int)Math.Round(x * 255.0 / 1023), i = 4 * x;
            correct &= packed.Pixels[i] == 0 && packed.Pixels[i+1] == 255 - v && packed.Pixels[i+2] == v
                && packed.Pixels[i+3] == (x % 4) * 85 && packed.Pixels[pitch+i] == v
                && packed.Pixels[pitch+i+1] == 0 && packed.Pixels[pitch+i+2] == 0 && packed.Pixels[pitch+i+3] == 0;
        }
        check(correct && !packed.Pixels.AsSpan(4096, 64).ContainsAnyExcept((byte)0x5a),
            "Render: DXGI 24 converts all RGB10 levels and A2 to BGRA8 without touching pitch padding");
        var a = Pattern(0);
        check(a.ChangedFraction(Pattern(0)) == 0 && a.ChangedFraction(Pattern(300)) > 0.005, "Render: hold comparison detects moving pixels, ignores padding");
        check(Refused(() => new VideoFrame(320, 192, 1280, []).Validate()), "Render: reject truncated image");
    }

    // Ten binary stripes identify each output. The lower half makes a hard red-to-blue cut at 5 s.
    private static VideoFrame Pattern(int index)
    {
        const int pitch = 320 * 4 + 64;
        var frame = new VideoFrame(320, 192, pitch, new byte[pitch * 192]);
        for(int y = 0; y < frame.Height; y++)
        for(int x = 0; x < frame.Width; x++)
        {
            uint rgb = y < 96 ? (((uint)index >> (x / 32)) & 1u) * 0x3fffffffu
                : index < 300 ? 0x000003ffu : 0x3ff00000u;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.Pixels.AsSpan(y * pitch + x * 4), rgb | 0xc0000000u);
        }
        frame.Normalize(24);
        return frame;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void Encode(string directory)
    {
        Directory.CreateDirectory(directory);
        var plan = new RenderSchedule(0, 300, 30, 60);
        string cancelled = Path.Combine(directory, "cancelled.mp4");
        using(var output = new VideoOutput(cancelled, plan))
        {
            output.Submit(0, Pattern(0));
            Wait(output, 1);
        }
        if(File.Exists(cancelled)) throw new Exception("Published incomplete video");
        foreach(bool slow in new[] { false, true })
        {
            var timer = Stopwatch.StartNew();
            using var output = new VideoOutput(Path.Combine(directory, slow ? "stall.mp4" : "normal.mp4"), plan);
            var cursor = new RenderCursor(plan);
            while(!cursor.Done)
            {
                cursor.Observe(cursor.ExpectedDelta);
                if(!cursor.WaitingForImage) continue;
                if(slow && cursor.Written == 300) { Thread.Sleep(3000); cursor.Observe(0); }
                output.Submit(cursor.Written, Pattern(cursor.Written));
                Wait(output, cursor.Written + 1);
                cursor.Commit(output.Written - 1);
            }
            if(!SpinWait.SpinUntil(() => output.Finished, 30000)) throw new TimeoutException();
            output.Publish();
            Console.WriteLine($"PASS  {output.Written} frames, stall={slow}, wall time {timer.Elapsed.TotalSeconds:F2}s");
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        static void Wait(VideoOutput output, int target)
        {
            if(!SpinWait.SpinUntil(() => output.Finished || output.Written == target, 10000)) throw new TimeoutException();
        }
    }
}
