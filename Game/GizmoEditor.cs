using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using System;
using System.Numerics;
using XcpCam.Core;

namespace XcpCam;

/// <summary>
/// In-world ImGuizmo for the selected camera node: translate / rotate the node's camera directly in the scene.
/// Matrices are taken from the active game camera exactly like Brio's posing overlay
/// (Brio/Game/Camera/CameraExtensions.cs GetViewMatrix / GetProjectionMatrix).
/// Node pose is stored relative to the GPose target; the gizmo works in world space.
/// </summary>
public sealed unsafe class GizmoEditor
{
    public enum Op { Translate, Rotate, Scale }

    public bool Enabled = true;
    public Op Operation = Op.Translate;
    public bool LocalSpace = true;
    public bool Snap;
    public float SnapTranslate = 0.1f;
    public float SnapRotateDeg = 5f;

    /// <summary>True while the user is dragging the gizmo (true on the first frame of a drag as well).</summary>
    public bool IsUsing { get; private set; }
    public bool IsOver { get; private set; }
    /// <summary>Set on the frame a drag begins, so callers can take an undo snapshot.</summary>
    public bool DragStarted { get; private set; }

    public static float MaxRange => NodeRange.MaxRange;
    private const float MaxStep = NodeRange.MaxStep;
    /// <summary>Set when the last change was clamped to <see cref="MaxRange"/> or rejected.</summary>
    public bool Limited { get; private set; }

    private bool _wasUsing;
    private ScaleDrag? _scaleDrag;
    private int _lastScaleFrame = -2;
    private static readonly uint[] ScaleColors = [0xFF0000AA, 0xFF00AA00, 0xFFAA0000];
    private const uint SelectedColor = 0x8A1080FF;
    private const uint ReferenceColor = 0xFF404040;
    private const float ScaleGripRadius = 6f;
    private Vector3 _startScale, _lastScale;
    private const int GizmoId = 0x58435043; // "XCPC"

    public static bool TryGetCameraMatrices(out Matrix4x4 view, out Matrix4x4 proj)
    {
        view = default; proj = default;
        var mgr = CameraManager.Instance();
        if(mgr == null) return false;
        var cam = mgr->GetActiveCamera();
        if(cam == null) return false;
        var scene = &cam->CameraBase.SceneCamera;
        var render = scene->RenderCamera;
        if(render == null) return false;

        view = scene->ViewMatrix;
        view.M44 = 1;
        proj = render->ProjectionMatrix;
        float far = render->FarPlane, near = render->NearPlane;
        proj.M33 = -(far + near) / (far - near);
        proj.M43 = -(2f * far * near) / (far - near);
        return true;
    }

    /// <summary>
    /// Draws and handles the gizmo for <paramref name="key"/>. Returns true when the node was changed this frame.
    /// </summary>
    public bool Draw(Keyframe key, Vector3 basePos, Quaternion baseRot)
    {
        DragStarted = false;
        IsUsing = false; IsOver = false;
        if(!Enabled) { _wasUsing = false; return false; }
        if(!TryGetCameraMatrices(out var view, out var proj)) return false;

        var worldPos = Vector3.Transform(key.Pos, baseRot) + basePos;
        var worldRot = Quaternion.Normalize(baseRot * key.Rot);
        var model = Matrix4x4.CreateFromQuaternion(worldRot) * Matrix4x4.CreateTranslation(worldPos);

        var io = ImGui.GetIO();
        // A gizmo behind the camera or far off screen projects to garbage that can cover the whole
        // screen, keeping IsOver true so the overlay swallows all game input. Skip it entirely.
        if(!XcpMath.IsFinite(worldPos) || !GizmoVisible(worldPos, view, proj)) { _wasUsing = false; return false; }
        ImGuizmo.SetID(GizmoId);
        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist(); // current (overlay) window, same as Brio's posing overlay
        ImGuizmo.SetRect(0, 0, io.DisplaySize.X, io.DisplaySize.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.Enable(true);

        // camera nodes have no scale: Scale mode moves them
        var op = Operation == Op.Rotate ? ImGuizmoOperation.Rotate : ImGuizmoOperation.Translate;
        var mode = LocalSpace ? ImGuizmoMode.Local : ImGuizmoMode.World;

        bool changed;
        if(Snap)
        {
            var snap = Operation != Op.Rotate ? new Vector3(SnapTranslate) : new Vector3(SnapRotateDeg);
            var delta = Matrix4x4.Identity;
            changed = ImGuizmo.Manipulate(&view.M11, &proj.M11, op, mode, &model.M11, &delta.M11, &snap.X);
        }
        else
            changed = ImGuizmo.Manipulate(ref view, ref proj, op, mode, ref model);

        IsUsing = ImGuizmo.IsUsing();
        IsOver = ImGuizmo.IsOver();
        ShowNativeAxisTooltip(op);
        ImGuizmo.SetID(0);

        if(IsUsing && !_wasUsing) DragStarted = true;
        _wasUsing = IsUsing;

        if(!changed) return false;

        if(!Matrix4x4.Decompose(model, out _, out var newRot, out var newPos)) return false;
        if(!XcpMath.IsFinite(newPos) || !XcpMath.IsFinite(newRot)) return false;

        var (rel, relRot) = XcpMath.WorldToRelative(newPos, Quaternion.Normalize(newRot), basePos, baseRot);
        if(!XcpMath.IsFinite(rel) || !XcpMath.IsFinite(relRot)) return false;
        Limited = false;
        if(Vector3.Distance(rel, key.Pos) > MaxStep) { Limited = true; return false; }
        bool worldSpace = basePos == Vector3.Zero &&
            (baseRot == Quaternion.Identity || MathF.Abs(Quaternion.Dot(Quaternion.Normalize(baseRot), Quaternion.Identity)) > 1f - 1e-7f);
        var clamped = worldSpace ? ClampRange(rel) : NodeRange.Clamp(rel);
        Limited = clamped != rel;
        if(Limited && Vector3.DistanceSquared(clamped, key.Pos) < 1e-10f && relRot == key.Rot) return false;
        key.Pos = clamped;
        key.Rot = relRot;
        return true;
    }

    /// <summary>Node positions are world coordinates; the limit is measured from the current GPose target.</summary>
    public static Vector3 ClampRange(Vector3 world) => NodeRange.ClampWorld(world);

    /// <summary>
    /// World-space transform gizmo for curve objects and curve points (Blender G / R / S). Same safety rules as
    /// the node gizmo: skipped when off screen, oversized single-frame jumps rejected, position range-limited.
    /// </summary>
    public bool DrawTransform(ref Vector3 position, ref Quaternion rotation, ref Vector3 scale, Op operation)
    {
        DragStarted = false;
        IsUsing = false; IsOver = false;
        if(operation == Op.Scale) return DrawScale(position, rotation, ref scale);
        _scaleDrag = null;
        if(!Enabled || !TryGetCameraMatrices(out var view, out var proj) ||
            !XcpMath.IsFinite(position) || !GizmoVisible(position, view, proj))
        {
            _wasUsing = false;
            return false;
        }
        var orientation = Quaternion.Normalize(rotation);
        var model = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(orientation) * Matrix4x4.CreateTranslation(position);
        var io = ImGui.GetIO();
        ImGuizmo.SetID(GizmoId + 1);
        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist();
        ImGuizmo.SetRect(0, 0, io.DisplaySize.X, io.DisplaySize.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.Enable(true);
        var op = operation == Op.Rotate ? ImGuizmoOperation.Rotate : ImGuizmoOperation.Translate;
        var mode = LocalSpace ? ImGuizmoMode.Local : ImGuizmoMode.World;
        bool changed;
        if(Snap)
        {
            var snap = operation == Op.Rotate ? new Vector3(SnapRotateDeg) : new Vector3(SnapTranslate);
            var delta = Matrix4x4.Identity;
            changed = ImGuizmo.Manipulate(&view.M11, &proj.M11, op, mode, &model.M11, &delta.M11, &snap.X);
        }
        else changed = ImGuizmo.Manipulate(ref view, ref proj, op, mode, ref model);
        IsUsing = ImGuizmo.IsUsing();
        IsOver = ImGuizmo.IsOver();
        ShowNativeAxisTooltip(op);
        ImGuizmo.SetID(0);
        DragStarted = IsUsing && !_wasUsing;
        _wasUsing = IsUsing;
        if(!changed) return false;
        if(!Matrix4x4.Decompose(model, out var s, out var r, out var p)) return false;
        if(!XcpMath.IsFinite(p) || !XcpMath.IsFinite(r) || !XcpMath.IsFinite(s)) return false;
        Limited = false;
        if(Vector3.Distance(p, position) > MaxStep) { Limited = true; return false; }
        var clamped = ClampRange(p);
        Limited = clamped != p;
        position = clamped;
        rotation = Quaternion.Normalize(r);
        scale = Vector3.Clamp(s, new Vector3(1e-3f), new Vector3(1e3f));
        return true;
    }
    public bool ScaleWantsInput(Vector3 position, Quaternion rotation)
    {
        if(!Enabled) return false;
        return (_scaleDrag.HasValue && ImGui.IsMouseDown(ImGuiMouseButton.Left) && _lastScaleFrame >= ImGui.GetFrameCount() - 1)
            || (ProjectScale(position, rotation)?.Pick(ImGui.GetIO().MousePos)).HasValue;
    }

    private static ScaleHandles? ProjectScale(Vector3 position, Quaternion rotation)
        => TryGetCameraMatrices(out var view, out var projection) && GizmoVisible(position, view, projection)
            ? ScaleHandles.Project(position, Quaternion.Normalize(rotation), view, projection, ImGui.GetIO().DisplaySize)
            : null;

    private bool DrawScale(Vector3 position, Quaternion rotation, ref Vector3 scale)
    {
        _wasUsing = false;
        Limited = false;
        int frame = ImGui.GetFrameCount();
        if(!Enabled || !ImGui.IsMouseDown(ImGuiMouseButton.Left) || _lastScaleFrame < frame - 1) _scaleDrag = null;
        _lastScaleFrame = frame;
        if(!Enabled || ProjectScale(position, rotation) is not { } handles)
        {
            _scaleDrag = null;
            return false;
        }

        var mouse = ImGui.GetIO().MousePos;
        var hovered = ImGui.IsWindowHovered() ? handles.Pick(mouse) : null;
        IsOver = hovered.HasValue;
        if(_scaleDrag == null && hovered is { } handle && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _scaleDrag = new ScaleDrag(handle, mouse, handles.PixelsPerFactor);
            _startScale = _lastScale = scale;
            DragStarted = true;
        }

        IsUsing = _scaleDrag.HasValue;
        var result = _startScale;
        if(_scaleDrag is { } drag)
        {
            float factor = drag.Factor(mouse, Snap);
            int axis = drag.Handle.Axis;
            if(axis == ScaleHandle.Uniform)
                result = Vector3.Clamp(_startScale * factor, new Vector3(.001f), new Vector3(1000f));
            else result[axis] = ScaleDrag.Apply(_startScale[axis], factor);
        }

        var draw = ImGui.GetWindowDrawList();
        var activeHandle = _scaleDrag?.Handle;
        DrawAxis(activeHandle?.Axis == 0 ? activeHandle : handles.X);
        DrawAxis(activeHandle?.Axis == 1 ? activeHandle : handles.Y);
        DrawAxis(activeHandle?.Axis == 2 ? activeHandle : handles.Z);
        int hot = activeHandle?.Axis ?? hovered?.Axis ?? -2;
        draw.AddCircleFilled(handles.Origin, ScaleGripRadius, hot == ScaleHandle.Uniform ? SelectedColor : 0xFFFFFFFF, 32);
        if(IsUsing)
        {
            float factor = hot == ScaleHandle.Uniform ? result.X / _startScale.X : result[hot] / _startScale[hot];
            var labelPosition = handles.Origin + new Vector2(14f);
            string label = $"{AxisName(hot)}: {factor:0.00}";
            draw.AddText(labelPosition + Vector2.One, 0xFF000000, label);
            draw.AddText(labelPosition, 0xFFFFFFFF, label);
        }
        else if(hovered is { } hoveredHandle)
            ShowAxisTooltip(Op.Scale, AxisName(hoveredHandle.Axis));

        if(!IsUsing || result == _lastScale) return false;
        scale = _lastScale = result;
        return true;

        void DrawAxis(ScaleHandle? candidate)
        {
            if(candidate is not { } axis) return;
            bool active = activeHandle?.Axis == axis.Axis;
            if(active && _scaleDrag is { } locked)
            {
                axis = locked.Handle;
                draw.AddLine(axis.LineStart, axis.Tip, ReferenceColor, 3f);
                draw.AddCircleFilled(axis.Tip, ScaleGripRadius, ReferenceColor, 32);
                float displacement = (result[axis.Axis] / _startScale[axis.Axis] - 1f) * locked.PixelsPerFactor;
                // Keep the active grip visible when the scale reaches its lower limit.
                float distance = MathF.Max(8f, Vector2.Distance(axis.Origin, axis.Tip) + displacement);
                // Large scales keep editing normally while the drawn grip stays within a bounded screen distance.
                float maxDistance = MathF.Max(8f, ImGui.GetIO().DisplaySize.Length());
                axis = axis with { Tip = axis.Origin + axis.Direction * MathF.Min(distance, maxDistance) };
            }
            uint color = active || hovered?.Axis == axis.Axis ? SelectedColor : ScaleColors[axis.Axis];
            draw.AddLine(axis.LineStart, axis.Tip, color, 3f);
            draw.AddCircleFilled(axis.Tip, ScaleGripRadius, color, 32);
        }
    }

    private void ShowNativeAxisTooltip(ImGuizmoOperation operation)
    {
        // The masked query reports every operation as hovered during a drag. ImGuizmo draws
        // its own drag labels, so use the mask only for an idle, hovered handle.
        if(IsUsing || !IsOver || !ImGui.IsWindowHovered()) return;

        if(operation == ImGuizmoOperation.Rotate)
        {
            string? axis = ImGuizmo.IsOver(ImGuizmoOperation.RotateScreen) ? I18n.T("gizmo.screen")
                : ImGuizmo.IsOver(ImGuizmoOperation.RotateX) ? "X"
                : ImGuizmo.IsOver(ImGuizmoOperation.RotateY) ? "Y"
                : ImGuizmo.IsOver(ImGuizmoOperation.RotateZ) ? "Z" : null;
            if(axis != null) ShowAxisTooltip(Op.Rotate, axis);
            return;
        }

        const ImGuizmoOperation x = ImGuizmoOperation.TranslateX;
        const ImGuizmoOperation y = ImGuizmoOperation.TranslateY;
        const ImGuizmoOperation z = ImGuizmoOperation.TranslateZ;
        string target = ImGuizmo.IsOver(x) ? "X" : ImGuizmo.IsOver(y) ? "Y" : ImGuizmo.IsOver(z) ? "Z"
            : ImGuizmo.IsOver(x | y) ? "XY" : ImGuizmo.IsOver(y | z) ? "YZ" : ImGuizmo.IsOver(z | x) ? "ZX"
            : I18n.T("gizmo.screen");
        ShowAxisTooltip(Op.Translate, target);
    }

    private static string AxisName(int axis) => axis switch { 0 => "X", 1 => "Y", 2 => "Z", _ => "XYZ" };

    private static void ShowAxisTooltip(Op operation, string axis)
    {
        string label = I18n.T(operation switch { Op.Rotate => "common.rotate", Op.Scale => "common.scale", _ => "common.move" });
        ImGui.SetTooltip($"{label} · {axis}");
    }

    private static bool GizmoVisible(Vector3 world, Matrix4x4 view, Matrix4x4 proj) => NodeRange.Visible(world, view, proj);
}
