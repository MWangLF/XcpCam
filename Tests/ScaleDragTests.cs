using System;
using System.Numerics;
using XcpCam.Core;

namespace XcpCam.Tests;

internal static class ScaleDragTests
{
    public static void Run(Action<bool, string> check)
    {
        var viewport = new Vector2(1200, 800);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, viewport.X / viewport.Y, .1f, 100f);
        var pivot = new Vector3(0, 0, -4);
        var center = viewport * .5f;
        ScaleHandles Project(Quaternion rotation) =>
            ScaleHandles.Project(pivot, rotation, Matrix4x4.Identity, projection, viewport)!.Value;

        var horizontal = new Vector2(45, 0);
        var vertical = new Vector2(0, -45);
        var roll = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var diagonal = Vector2.Normalize(new Vector2(1, -1));
        var configurations = new[]
        {
            (Axis: 0, Rotation: Quaternion.Identity, Offset: horizontal),
            (Axis: 1, Rotation: Quaternion.Identity, Offset: vertical),
            (Axis: 2, Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2), Offset: -vertical),
            (Axis: 2, Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2), Offset: vertical),
            (Axis: 0, Rotation: roll, Offset: diagonal * 45f),
        };
        foreach(var item in configurations)
        {
            var handles = Project(item.Rotation);
            var start = center + item.Offset;
            var pick = handles.Pick(start);
            check(pick?.Axis == item.Axis, $"scale drag selects the projected axis {item.Axis} at {item.Offset}");
            if(pick is not { } handle || handle.Axis < 0) continue;
            var drag = new ScaleDrag(handle, start, handles.PixelsPerFactor);
            check(handles.Pick(handle.Tip) == handle, "scale drag can pick its own drawn grip");
            float Apply(float original, Vector2 mouse, bool snap) => ScaleDrag.Apply(original, drag.Factor(mouse, snap));
            var direction = Vector2.Normalize(item.Offset);
            var tangent = new Vector2(-direction.Y, direction.X);
            check(MathF.Abs(Apply(2f, drag.Start + direction * 30f + tangent * 20f, false) - 3f) < 1e-5f,
                "scale drag uses identical gain along each projected axis and ignores perpendicular motion");
            check(Apply(2f, drag.Start, false) == 2f && Apply(2f, drag.Start - direction * 80f, false) == .001f,
                "scale drag returns to its initial value and clamps inward movement");
            check(MathF.Abs(Apply(2f, drag.Start + direction * 8f, true) - 2.2f) < 1e-5f &&
                Apply(990f, drag.Start + direction * 60f, false) == 1000f, "scale drag preserves snap and upper clamp");
        }
        var headOn = Project(Quaternion.Identity);
        check(headOn.Pick(center + new Vector2(4, -4))?.Axis == ScaleHandle.Uniform, "scale drag gives the center grip priority");
        var foreshortened = Quaternion.CreateFromAxisAngle(new Vector3(diagonal.Y, -diagonal.X, 0), .08f);
        check(headOn.Z == null && Project(foreshortened).Z == null, "scale drag omits Z when its screen direction is too short");
        var x = new ScaleHandle(0, center, center + horizontal);
        var z = x with { Axis = 2, Tip = x.Tip + new Vector2(0, 5) };
        var overlapping = new ScaleHandles(center, 60f, x, null, z);
        check(overlapping.Pick(z.Tip) == z && overlapping.Pick(x.Tip) == x,
            "overlapping scale hit areas select the nearest drawn axis");
    }
}
