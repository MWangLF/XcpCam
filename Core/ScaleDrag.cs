using System;
using System.Numerics;

namespace XcpCam.Core;

public readonly record struct ScaleHandle(int Axis, Vector2 Origin, Vector2 Tip)
{
    public const int Uniform = -1;
    public Vector2 Direction => Axis == Uniform ? Vector2.UnitX : Vector2.Normalize(Tip - Origin);
    public Vector2 LineStart => Vector2.Lerp(Origin, Tip, .1f);

    public float DistanceSquared(Vector2 mouse)
    {
        var start = LineStart;
        var segment = Tip - start;
        float fraction = Math.Clamp(Vector2.Dot(mouse - start, segment) / segment.LengthSquared(), 0, 1);
        return Vector2.DistanceSquared(mouse, start + segment * fraction);
    }
}

/// <summary>The same projected segments drive drawing, hit testing and drag direction.</summary>
public readonly record struct ScaleHandles(Vector2 Origin, float PixelsPerFactor, ScaleHandle? X, ScaleHandle? Y, ScaleHandle? Z)
{
    private const float MinAxisPixels = 16f;
    private const float CenterRadius = 8f;
    private const float HitRadius = 9f;

    public static ScaleHandles? Project(Vector3 pivot, Quaternion rotation, Matrix4x4 view, Matrix4x4 projection, Vector2 viewport)
    {
        var matrix = view * projection;
        var cameraRight = new Vector3(view.M11, view.M21, view.M31);
        if(!TryProject(pivot, matrix, viewport, out var origin) ||
            !TryProject(pivot + cameraRight, matrix, viewport, out var right)) return null;
        float pixels = .05f * MathF.Max(viewport.X, viewport.Y);
        float rightLength = Vector2.Distance(origin, right);
        if(!float.IsFinite(rightLength) || rightLength < 1e-5f || !(pixels > 0)) return null;
        float worldLength = pixels / rightLength;

        ScaleHandle? Axis(int index, Vector3 basis)
        {
            var axis = Vector3.Transform(basis, rotation) * worldLength;
            bool hasPositive = TryProject(pivot + axis, matrix, viewport, out var positive);
            bool hasNegative = TryProject(pivot - axis, matrix, viewport, out var negative);
            if(!hasPositive && !hasNegative) return null;
            var tip = hasNegative && (!hasPositive || Vector2.DistanceSquared(origin, negative) > Vector2.DistanceSquared(origin, positive) + .01f)
                ? negative : positive;
            return Vector2.DistanceSquared(origin, tip) >= MinAxisPixels * MinAxisPixels ? new ScaleHandle(index, origin, tip) : null;
        }

        return new ScaleHandles(origin, pixels, Axis(0, Vector3.UnitX), Axis(1, Vector3.UnitY), Axis(2, Vector3.UnitZ));
    }

    public ScaleHandle? Pick(Vector2 mouse)
    {
        if(Vector2.DistanceSquared(mouse, Origin) <= CenterRadius * CenterRadius)
            return new ScaleHandle(ScaleHandle.Uniform, Origin, Origin);
        ScaleHandle? hit = null;
        float best = HitRadius * HitRadius;
        // Test in reverse drawing order so the topmost axis wins an exact tie.
        Consider(Z); Consider(Y); Consider(X);
        return hit;

        void Consider(ScaleHandle? candidate)
        {
            if(candidate is not { } handle) return;
            float distance = handle.DistanceSquared(mouse);
            if(distance >= best) return;
            hit = handle;
            best = distance;
        }
    }

    private static bool TryProject(Vector3 point, Matrix4x4 matrix, Vector2 viewport, out Vector2 projected)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), matrix);
        projected = default;
        if(!float.IsFinite(clip.W) || clip.W <= 1e-5f) return false;
        projected = new Vector2(.5f + .5f * clip.X / clip.W, .5f - .5f * clip.Y / clip.W) * viewport;
        return float.IsFinite(projected.X) && float.IsFinite(projected.Y);
    }
}

public readonly record struct ScaleDrag(ScaleHandle Handle, Vector2 Start, float PixelsPerFactor)
{
    public float Factor(Vector2 mouse, bool snap)
    {
        float distance = Vector2.Dot(mouse - Start, Handle.Direction);
        if(!float.IsFinite(distance)) return 1f;
        float factor = 1f + distance / (Handle.Axis == ScaleHandle.Uniform ? 100f : PixelsPerFactor);
        return snap ? MathF.Round(factor * 10f, MidpointRounding.AwayFromZero) * .1f : factor;
    }

    public static float Apply(float original, float factor) => Math.Clamp(original * factor, .001f, 1000f);
}
