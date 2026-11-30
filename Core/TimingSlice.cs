using System;

namespace XcpCam.Core;

// A split keeps a frozen, constrained timing curve in its original frame domain.
// Editable integer keys stay on MotionInterval. Further splits compose these maps.
internal sealed record TimingSource(int Start, int End, int HoldFrames, FCurve Curve)
{
    public double Evaluate(double frame)
    {
        if(frame >= End) return 1;
        double release = Math.Min((double)End, (double)Start + HoldFrames);
        if(frame <= release) return 0;
        double time = Start + (frame - release) * ((double)End - Start) / (End - release);
        return Math.Clamp(Curve.EvaluateOrdered(time), 0, 1);
    }
}

internal sealed record TimingSlice(TimingSource? Source, double FrameStart, double FrameEnd, double ValueStart, double ValueSpan)
{
    private static readonly TimingSlice Linear = new(null, 0, 1, 0, 1);

    public static TimingSlice Whole(TimingSource source) => new(source, source.Start, source.End, 0, 1);

    public double Evaluate(double fraction)
    {
        if(Source == null) return fraction;
        double value = Source.Evaluate(FrameAt(fraction));
        return Math.Clamp((value - ValueStart) / ValueSpan, 0, 1);
    }

    public TimingSlice Slice(double from, double to, double low, double high)
    {
        double span = high - low;
        if(Source == null || span <= 1e-14) return Linear;
        // A child normalizes a subrange of its parent's [0, 1] output. The intermediate
        // clamp is redundant, so both normalizations can use the original curve directly.
        return new(Source, FrameAt(from), FrameAt(to), ValueStart + ValueSpan * low, ValueSpan * span);
    }

    private double FrameAt(double fraction) => fraction == 1 ? FrameEnd : FrameStart + (FrameEnd - FrameStart) * fraction;
}
