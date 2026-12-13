using System;

namespace XcpCam.Core;

/// <summary>Project frames [Start, End). Step zero is the first output. Negative steps simulate from project zero.</summary>
public sealed class RenderSchedule
{
    public int Start { get; }
    public int End { get; }
    public int ProjectFps { get; }
    public int Fps { get; }
    public int SubstepMultiplier { get; }
    /// <summary>Requested bone update frequency in tenths of a hertz. Zero leaves native cadence alone.</summary>
    public int PhysicsTenths { get; }
    public int StepsPerFrame { get; }
    public int Rate => StepsPerFrame * Fps;
    public int Count { get; }
    public int FirstStep { get; }

    public RenderSchedule(int start, int end, int projectFps, int fps, int substepMultiplier = 1, int physicsTenths = 0)
    {
        if(start < 0 || end <= start || projectFps is < 1 or > 240 || fps is < 1 or > 240)
            throw new ArgumentOutOfRangeException(nameof(start));
        if(substepMultiplier is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(substepMultiplier));
        Start = start;
        End = end;
        ProjectFps = projectFps;
        Fps = fps;
        SubstepMultiplier = substepMultiplier;
        if(physicsTenths != 0 && physicsTenths is < 10 or > 2400) throw new ArgumentOutOfRangeException(nameof(physicsTenths));
        PhysicsTenths = physicsTenths;
        // At most one integration per simulator per native tick. Keep output frames on the same grid.
        int baseSteps = ((60 + fps - 1) / fps) * substepMultiplier;
        StepsPerFrame = Math.Max(baseSteps, (physicsTenths + 10 * fps - 1) / (10 * fps));
        Count = checked((int)(((long)(end - start) * fps + projectFps - 1) / projectFps));
        FirstStep = checked(-(int)(((long)start * Rate + projectFps - 1) / projectFps));
        _ = checked(Count * StepsPerFrame);
    }

    // A fractional initial pre-roll step keeps the in point exact even at unrelated frame rates.
    private long Units(int step) => Math.Max(0, (long)Start * Rate + (long)step * ProjectFps);
    public double ProjectFrame(int step) => Units(step) / (double)Rate;
    public double Seconds(int step) => Units(step) / ((double)Rate * ProjectFps);
    public float Delta(int step) => step == FirstStep ? 0 : (float)(Seconds(step) - Seconds(step - 1));
    public bool IsOutput(int step) => step >= 0 && step % StepsPerFrame == 0 && step / StepsPerFrame < Count;
    public long Timestamp(int index) => (long)index * TimeSpan.TicksPerSecond / Fps;

    // Compare absolute integration counts. Fractional targets and pre-roll never accumulate drift.
    private long PhysicsTicks(int step) => Units(step) * PhysicsTenths / (10L * Rate * ProjectFps);
    public bool PhysicsDue(int step) => step > FirstStep && PhysicsTicks(step) > PhysicsTicks(step - 1);
}

/// <summary>Only a confirmed simulation tick or a matching encoder acknowledgement may advance the cursor.</summary>
public sealed class RenderCursor(RenderSchedule schedule)
{
    public int Step { get; private set; } = schedule.FirstStep;
    public int Written { get; private set; }
    public bool WaitingForImage { get; private set; }
    public bool Done => Written == schedule.Count;
    public float ExpectedDelta => WaitingForImage || Done ? 0 : schedule.Delta(Step);

    public void Observe(float delta)
    {
        if(!float.IsFinite(delta) || MathF.Abs(delta - ExpectedDelta) > ExpectedDelta * 0.0001f)
            throw new InvalidOperationException(I18n.T("render.delta", ExpectedDelta, delta));
        if(WaitingForImage || Done) return;
        if(schedule.IsOutput(Step)) WaitingForImage = true;
        else Step++;
    }

    public void Commit(int index)
    {
        if(!WaitingForImage || index != Written) throw new InvalidOperationException(I18n.T("render.order"));
        Written++;
        WaitingForImage = false;
        Step++;
    }
}
