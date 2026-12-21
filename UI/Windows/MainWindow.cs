using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using System;
using System.Linq;
using System.Numerics;
using XcpCam.BrioInterop;
using XcpCam.Core;
using XcpCam.Application;

namespace XcpCam;

public sealed partial class MainWindow : Window, IDisposable
{
    private readonly ITargetManager _targets;
    private readonly IClientState _clientState;
    private readonly BrioBridge _brio;
    private readonly Overlay _overlay;
    private readonly GizmoEditor _gizmo = new();
    private readonly CurveTool _curveTool;
    private readonly BoneSource _bones;
    private readonly ConstraintPanel _constraints;
    private readonly TimelineWidget _tlw = new();
    private readonly GraphEditor _graph = new();
    private int _graphShot;
    private Guid _graphNode;
    private int _bakeCamIndex;

    public readonly FileDialogManager FileDialog = new();

    private readonly EditorSession _session;
    private CamTimeline _tl => _session.Timeline;
    private ShotComposer? _comp => _session.Composition.Composer;
    private EditorPlayback Playback => _session.Playback;
    private CameraNodeEditor Nodes => _session.Nodes;
    private TimelineSync _sync => _session.Sync;
    private TimelineBake _bake => _session.Bake;
    private bool _wasGpose, _openedByGpose;

    private enum MainTab { Timeline, Graph }
    private MainTab _activeTab = MainTab.Timeline;
    private IDisposable? _styleScope;
    private bool _sidebarResizing;
    private bool _headerResizing;
    private int _lastDrawnFrame = -10;
    private bool _forceExpand;

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly bool[] _shortcutDown = new bool[Enum.GetValues<Shortcut>().Length];
    private long _seenSelection = -1;

    // ---- Shared window and viewport controls ----
    public Configuration Config => _config;
    public Overlay Overlay => _overlay;
    public GizmoEditor Gizmo => _gizmo;
    public CurveTool CurveTool => _curveTool;
    public bool IsExpanded => IsOpen && _lastDrawnFrame >= ImGui.GetFrameCount() - 1;

    public Action? OnOpenSettings;
    public Action? OnOpenMiniTimelineSettings;
    public Action? OnToggleViewportToolbar;
    public Func<bool>? IsPathWindowOpen;
    public Action<bool?>? SetPathWindowOpen;
    public Func<bool>? IsConstraintsWindowOpen;
    public Action<bool?>? SetConstraintsWindowOpen;
    public Func<bool>? IsBrioWindowOpen;
    public Action<bool?>? SetBrioWindowOpen;
    public Action? OnGposeAutoOpened;
    public Action? OnGposeAutoClose;

    /// <summary>Manual open/close trigger (/xcpcam, OpenMainUi): opening manually clears GPose auto-open ownership.</summary>
    public void ToggleManual()
    {
        if(!IsOpen) _openedByGpose = false;
        Toggle();
    }

    public void ExpandAndFocus()
    {
        IsOpen = true;
        _forceExpand = true;
    }

    public void HandleExternalShortcuts(bool focused) => HandleShortcuts(focused);

    public void DrawPathWindow()
    {
        HandleShortcuts(ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows));
        _curveTool.DrawPanel(_clientState.IsGPosing, _config.UseBrioTheme);
    }

    public void DrawConstraintsWindow()
    {
        HandleShortcuts(ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows));
        _constraints.Draw(_clientState.IsGPosing, _config.UseBrioTheme);
    }

    public void DrawBrioWindow()
    {
        HandleShortcuts(ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows));
        DrawBrioTab(_clientState.IsGPosing, _config.UseBrioTheme);
    }

    public bool CurveOwnsGizmo => _curveTool.OwnsGizmo;
    public bool GizmoRotateLocked => !_curveTool.OwnsGizmo && _tl.SelectedNodes.Count <= 1 && Selected is { } locked && Nodes.RotationLocked(locked);
    public bool CanCutAtPlayhead => Nodes.PlayheadCutTarget() is { } cutNode
        ? Nodes.CanToggleCut(cutNode)
        : _clientState.IsGPosing && _tl.Keys.Count > 0;

    internal string PlayheadCutTooltip(Keyframe cutNode)
    {
        if(!Nodes.CanToggleCut(cutNode)) return I18n.T("inspector.cut_first_tip");
        var owner = _tl.TrackOf(cutNode) ?? _tl.ActiveTrack;
        int idx = owner.Keys.OrderBy(k => k.Frame).ToList().IndexOf(cutNode) + 1;
        return I18n.T(cutNode.CutIn ? "timeline.btn_cut_toggle_off_tip" : "timeline.btn_cut_toggle_on_tip", owner.Name, idx, cutNode.Frame);
    }
    public bool CanDeleteSelection => _curveTool.Selection.Count > 0 || _tl.SelectedNodes.Count > 0 || Selected != null;

    public string ToolbarContextHeader
    {
        get
        {
            if(_curveTool.OwnsGizmo && _curveTool.Curve is { } curve)
                return _curveTool.EditMode ? I18n.T("toolbar.ctx.curve_points", _curveTool.Selection.Count) : curve.Name;
            var group = Nodes.SelectedGroup();
            if(group.Count > 1) return I18n.T("toolbar.ctx.camera_group", group.Count);
            if(Selected is { } k)
            {
                var owner = _tl.TrackOf(k) ?? _tl.ActiveTrack;
                return I18n.T("toolbar.ctx.camera_node", owner.Keys.IndexOf(k) + 1, k.Frame);
            }
            return I18n.T("toolbar.ctx.quick_actions");
        }
    }

    public void TriggerDelete() { if(!_curveTool.DeleteSelected()) Nodes.DeleteSelectedNodes(); }

    /// <summary>Opens the standalone settings window (Dalamud OpenConfigUi).</summary>
    public void OpenSettings() => OnOpenSettings?.Invoke();

    internal MainWindow(ITargetManager targets, IClientState clientState, BrioBridge brio, Overlay overlay,
        BoneSource bones, Configuration config, Action saveConfig, EditorSession session)
        : base("XcpCam###xcpcam_main")
    {
        _targets = targets;
        _bones = bones;
        _clientState = clientState;
        _brio = brio;
        _overlay = overlay;
        _session = session;
        _config = config; _saveConfig = saveConfig;
        NodeRange.MaxRange = config.MovementLimit;
        overlay.Enabled = config.OverlayEnabled; overlay.ShowPath = config.ShowPath; overlay.ShowFrustums = config.ShowFrustums;
        overlay.ShowLabels = config.ShowLabels; overlay.SpeedColors = config.SpeedColors; overlay.FrustumSize = config.FrustumSize;
        _tlw.HeaderWidth = config.TimelineHeaderWidth > 1f ? config.TimelineHeaderWidth : 196f;
        _tlw.BeforeTrackEdit = _tl.Snapshot;
        _curveTool = new CurveTool(_tl, overlay, _gizmo, bones, Nodes.ShotFor, n => Nodes.WriteNodePose(n, true, false, false), _session.SetStatus);
        _tlw.Curves = _curveTool;
        _constraints = new ConstraintPanel(_tl, bones, _session.SetStatus, _session.Recorder.StartRecording, () => _session.Recorder.IsRecording, _session.Recorder.StopRecording);
        Size = new Vector2(1060, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(760, 440),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void PreDraw()
    {
        if(_forceExpand)
        {
            ImGui.SetNextWindowCollapsed(false, ImGuiCond.Always);
            ImGui.SetNextWindowFocus();
            _forceExpand = false;
        }
        _styleScope = XcpStyle.PushWindow(_config.UseBrioTheme);
    }

    public override void PostDraw()
    {
        _styleScope?.Dispose();
        _styleScope = null;
    }

    /// <summary>Which character's animation bar drives the timeline. Brio's "all actors" play / freeze / stop
    /// act on every character; the timeline follows this one only.</summary>
    private void DrawAnimationActorPicker(bool compact = false)
    {
        string label = string.IsNullOrEmpty(Playback.AnimationActorName)
            ? (_targets.GPoseTarget is { } t ? I18n.T("brio.actor_current_gpose_named", t.Name.TextValue) : I18n.T("brio.actor_current_gpose"))
            : Playback.AnimationActorName;
        string comboLbl = compact ? I18n.T("brio.actor_label_compact") : I18n.T("brio.actor_label");
        ImGui.SetNextItemWidth(compact ? MathF.Max(100f * XcpStyle.Scale, UiWidgets.InnerAvailWidth - ImGui.CalcTextSize(comboLbl).X - 14f * XcpStyle.Scale) : 240f * XcpStyle.Scale);
        if(ImGui.BeginCombo(compact ? $"{comboLbl}##anim_act_c" : $"{comboLbl}##anim_act", label))
        {
            if(ImGui.Selectable($"{I18n.T("brio.actor_current_gpose")}##gpose_act", string.IsNullOrEmpty(Playback.AnimationActorName))) Playback.SetAnimationActor("", -1);
            foreach(var (index, name) in _bones.Characters())
                if(ImGui.Selectable($"{name}##{index}", Playback.AnimationActorName == name && Playback.AnimationActorIndex == index)) Playback.SetAnimationActor(name, index);
            ImGui.EndCombo();
        }
        UiWidgets.Tooltip(I18n.T("brio.actor_tip"));
    }

    public void Dispose()
    {
        _importCancel?.Cancel();
        _importCancel?.Dispose();
    }

    private Keyframe? Selected { get => Nodes.Selected; set => Nodes.Selected = value; }

    internal void UpdateGposeVisibility(bool gpose)
    {
        if(!gpose && _wasGpose)
        {
            if(_openedByGpose && _config.OpenOnGPose)
            {
                IsOpen = false;
                OnGposeAutoClose?.Invoke();
            }
            _openedByGpose = false;
        }
        else if(gpose && !_wasGpose && _config.OpenOnGPose && !IsOpen)
        {
            OnGposeAutoOpened?.Invoke();
            IsOpen = true;
            _openedByGpose = true;
        }
        _wasGpose = gpose;
    }

    // ------------------------------------------------------------------ overlay (drawn in OverlayWindow)

    private bool GizmoBusy => _gizmo.Enabled && (_curveTool.OwnsGizmo ? _curveTool.HasGizmoTarget : Selected != null || _tl.SelectedNodes.Count > 1)
        && (_gizmo.IsOver || _gizmo.IsUsing);
    // the overlay only takes the mouse over the gizmo or a pickable node / curve point, so the game camera keeps working elsewhere
    private bool ScaleWantsInput => _clientState.IsGPosing && _curveTool.ScaleWantsInput();
    public bool OverlayWantsInput => _nodeMenuOpen || GizmoBusy || ScaleWantsInput || _hoverNode != null || _curveTool.Hover != null || _curveTool.HoverFollow != null;
    private Keyframe? _hoverNode;
    private bool _overlayFocused;

    /// <summary>Click a node camera in the game view to select it; Ctrl+click adds/removes it from the selection.</summary>
    private int _shortcutFrame = -1;
    private int _focusedFrame = -1;

    private void HandleShortcuts(bool? windowFocused = null)
    {
        int frame = ImGui.GetFrameCount();
        if(windowFocused == true) _focusedFrame = frame;
        if(frame == _shortcutFrame) return;
        _shortcutFrame = frame;
        bool pluginFocused = _focusedFrame >= frame - 1;
        static bool Down(int key) => (Win32.GetAsyncKeyState(key) & 0x8000) != 0;
        int mods = (Down(0x11) ? 1 : 0) | (Down(0x10) ? 2 : 0) | (Down(0x12) ? 4 : 0);
        bool accepted = Win32.GameIsForeground() && !ImGui.GetIO().WantTextInput
            && (!ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow) || pluginFocused || _overlayFocused)
            && !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        for(int i = 0; i < _shortcutDown.Length; i++)
        {
            var action = (Shortcut)i;
            if(!ShortcutBindings.IsKeyboard(action)) continue;
            int chord = _config.Shortcuts.Get(action), key = chord & 255;
            bool down = key != 0 && Down(key);
            bool pressed = down && !_shortcutDown[i];
            _shortcutDown[i] = down;
            if(!pressed || !accepted || mods != (chord >> 8)) continue;
            switch(action)
            {
                case Shortcut.Undo when _tl.CanUndo: _session.RestoreHistory(redo: false); break;
                case Shortcut.Redo when _tl.CanRedo: _session.RestoreHistory(redo: true); break;
                case Shortcut.ToggleCut when !_curveTool.OwnsGizmo && _tl.SelectedNodes.Count <= 1 && Selected is { } node && Nodes.CanToggleCut(node):
                    Nodes.ToggleNodeCut(node); break;
                case Shortcut.Delete: if(!_curveTool.DeleteSelected()) Nodes.DeleteSelectedNodes(); break;
                case Shortcut.AnchorTimeline or Shortcut.AnchorCamera when _curveTool.SelectedPoints().Count > 0:
                    AnchorSelectedCurve(action == Shortcut.AnchorTimeline); break;
            }
        }
    }

    private void AnchorSelectedCurve(bool timeline)
    {
        if(_curveTool.AnchorTrack is not { } track) { _session.SetStatus(I18n.T("anchor.err_unfollowed"), true); return; }
        if(_tl.AnchorCurve(track, timeline))
            _session.SetStatus(timeline
                ? I18n.T("anchor.ok_timeline", track.FollowCurve?.Name ?? "", CamTimeline.TimelineAnchorNotice)
                : I18n.T("anchor.ok_camera", track.FollowCurve?.Name ?? ""), false);
        else if(timeline && !CamTimeline.CurveAnchoredToTimeline(track)) _session.SetStatus(I18n.T("anchor.err_no_visit"), true);
        else _session.SetStatus(timeline ? I18n.T("anchor.already_timeline") : I18n.T("anchor.already_camera"), false);
    }

    /// <summary>Anchor mode of the whole followed curve (anchoring is per curve, never per point).</summary>
    private void DrawCurveAnchorMode(CamTrack track, bool brioTheme)
    {
        bool anchored = CamTimeline.CurveAnchoredToTimeline(track);
        int mode = anchored ? 1 : 0;
        string note = I18n.T("anchor.scope_note");
        if(UiWidgets.Segmented("curve_anchor_seg", ref mode, [I18n.T("anchor.camera"), I18n.T("anchor.timeline")], brioTheme, UiWidgets.InnerAvailWidth,
            [I18n.T("anchor.camera_tip", note),
             I18n.T("anchor.timeline_tip", CamTimeline.TimelineAnchorNotice, note)]))
        {
            AnchorSelectedCurve(mode == 1);
        }
    }

    /// <summary>Inspector for curve points selected on a following track's lane or in the game view (N-Panel).</summary>
    private void DrawCurvePointInspector(CurveObject curve, System.Collections.Generic.List<(int spline, int index, CurvePoint point)> points, bool brioTheme)
    {
        float s = XcpStyle.Scale;
        var track = _curveTool.AnchorTrack;
        var times = (track?.Shots.FirstOrDefault()?.CurvePointTimes() ?? []).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        double? FrameOf(Guid id) => track?.FollowPath?.TimeAnchors.TryGetValue(id, out double f) == true ? f
            : times.TryGetValue(id, out var t) ? t.Frame : null;

        if(points.Count == 1)
        {
            var (si, index, point) = points[0];
            UiWidgets.SectionHeader($"{curve.Name} · P{index + 1}", brioTheme, FontAwesomeIcon.BezierCurve);

            if(track?.FollowPath == null)
                ImGui.TextDisabled(I18n.T("inspector.cp_unfollowed"));
            else
            {
                bool anchored = CamTimeline.CurveAnchoredToTimeline(track);
                DrawCurveAnchorMode(track, brioTheme);
                ImGui.Spacing();
                if(FrameOf(point.Id) is double frame)
                {
                    double f = frame;
                    string jumpLbl = I18n.T("common.jump");
                    float jumpW = MathF.Max(52f * s, ImGui.CalcTextSize(jumpLbl).X + 28f * s);
                    string frameLbl = I18n.T("common.frame");
                    ImGui.SetNextItemWidth(MathF.Max(70f * s, UiWidgets.InnerAvailWidth - jumpW - ImGui.CalcTextSize(frameLbl).X - 18f * s));
                    if(ImGui.InputDouble($"{frameLbl}##curvepoint", ref f, 1, 10, "%.3f")) _tl.SetCurvePointAnchor(track, point.Id, f);
                    UiWidgets.Tooltip(anchored ? I18n.T("inspector.cp_frame_anchored_tip") : I18n.T("inspector.cp_frame_camera_tip"));
                    ImGui.SameLine(0, 4f * s);
                    if(UiWidgets.IconTextButton("cp_jump", FontAwesomeIcon.ArrowRight, jumpLbl, I18n.T("inspector.cp_jump_tip"), size: new Vector2(jumpW, 0), brioTheme: brioTheme))
                        Playback.SeekPlayhead((float)f);

                    if(times.TryGetValue(point.Id, out var t))
                        ImGui.TextDisabled(I18n.T("inspector.cp_factor", $"{t.Factor * 100:0.00}"));

                    if(track.FollowPath!.LoopEndFrame is double loopEnd && index == 0 && anchored)
                    {
                        double e = loopEnd;
                        string loopLbl = I18n.T("inspector.cp_loop_end");
                        ImGui.SetNextItemWidth(MathF.Max(70f * s, UiWidgets.InnerAvailWidth - jumpW - ImGui.CalcTextSize(loopLbl).X - 18f * s));
                        if(ImGui.InputDouble($"{loopLbl}##curvepoint", ref e, 1, 10, "%.3f")) _tl.SetCurvePointAnchor(track, point.Id, e, loopEnd: true);
                        UiWidgets.Tooltip(I18n.T("inspector.cp_loop_end_tip"));
                        ImGui.SameLine(0, 4f * s);
                        if(UiWidgets.IconTextButton("cp_jump_e", FontAwesomeIcon.ArrowRight, jumpLbl, I18n.T("inspector.cp_jump_loop_tip"), size: new Vector2(jumpW, 0), brioTheme: brioTheme))
                            Playback.SeekPlayhead((float)loopEnd);
                    }
                }
                else ImGui.TextColored(XcpStyle.Warning, I18n.T("inspector.cp_unvisited"));
            }

            ImGui.Spacing();
            var world = curve.ToWorld(point.Co);
            string posLbl = I18n.T("inspector.cp_pos");
            ImGui.SetNextItemWidth(MathF.Max(100f * s, UiWidgets.InnerAvailWidth - ImGui.CalcTextSize(posLbl).X - 14f * s));
            bool moved = ImGui.DragFloat3($"{posLbl}##curvepoint", ref world, 0.01f);
            if(ImGui.IsItemActivated()) _tl.Snapshot();
            if(moved) { CurveEdit.MovePoint(curve.Splines[si], index, curve.ToLocal(world)); curve.Touch(); _tl.Touch(); }
            if(curve.Splines[si].Type == SplineType.Bezier) _curveTool.DrawHandleTypeControl(brioTheme, compact: true);
            _curveTool.DrawPointProperties(curve, [point], compact: true);

            ImGui.Spacing();
            float halfW = MathF.Max(60f * s, (UiWidgets.InnerAvailWidth - 6f * s) * 0.5f);
            if(UiWidgets.IconTextButton("cp_clr", FontAwesomeIcon.Times, I18n.T("common.deselect"), size: new Vector2(halfW, 0), brioTheme: brioTheme))
                _curveTool.ClearSelection();
            ImGui.SameLine(0, 6f * s);
            if(UiWidgets.DangerButton("cp_del", FontAwesomeIcon.TrashAlt, I18n.T("common.delete"), I18n.T("inspector.cp_delete_tip"), new Vector2(halfW, 0), brioTheme))
                _curveTool.DeleteSelected();
            return;
        }

        UiWidgets.SectionHeader(I18n.T("inspector.cps_title", curve.Name, points.Count), brioTheme, FontAwesomeIcon.ObjectGroup);
        var frames = points.Select(p => FrameOf(p.point.Id)).OfType<double>().ToList();
        if(frames.Count > 0)
            ImGui.TextDisabled(I18n.T("inspector.time_range", Math.Round(frames.Min()), Math.Round(frames.Max())) +
                (frames.Count < points.Count ? I18n.T("inspector.cps_unvisited_suffix", points.Count - frames.Count) : ""));

        var center = points.Aggregate(Vector3.Zero, (sum, p) => sum + curve.ToWorld(p.point.Co)) / points.Count;
        var pos = center;
        string ctrLbl = I18n.T("inspector.group_center");
        ImGui.SetNextItemWidth(MathF.Max(100f * s, UiWidgets.InnerAvailWidth - ImGui.CalcTextSize(ctrLbl).X - 14f * s));
        bool changed = ImGui.DragFloat3($"{ctrLbl}##curvepoints", ref pos, 0.01f);
        if(ImGui.IsItemActivated()) _tl.Snapshot();
        if(changed)
        {
            var delta = pos - center;
            foreach(var (si, index, point) in points) CurveEdit.MovePoint(curve.Splines[si], index, curve.ToLocal(curve.ToWorld(point.Co) + delta));
            curve.Touch(); _tl.Touch();
        }
        _curveTool.DrawPointProperties(curve, points.Select(p => p.point).ToList(), compact: true);
        ImGui.Spacing();
        if(track != null) DrawCurveAnchorMode(track, brioTheme);
        else ImGui.TextDisabled(I18n.T("inspector.cps_unfollowed"));

        ImGui.Spacing();
        float btnHalf = MathF.Max(60f * s, (UiWidgets.InnerAvailWidth - 6f * s) * 0.5f);
        if(UiWidgets.IconTextButton("cps_clr", FontAwesomeIcon.Times, I18n.T("common.deselect"), size: new Vector2(btnHalf, 0), brioTheme: brioTheme))
            _curveTool.ClearSelection();
        ImGui.SameLine(0, 6f * s);
        if(UiWidgets.DangerButton("cps_del", FontAwesomeIcon.TrashAlt, I18n.T("inspector.delete_count", points.Count), I18n.T("inspector.cps_delete_tip"), new Vector2(btnHalf, 0), brioTheme))
            _curveTool.DeleteSelected();
    }

    private const string NodeMenu = "##xcpcam_node_menu";
    private readonly record struct NodeHit(Guid Id, CurveSelection? Part, Guid? CurveId);
    private NodeHit? _rightPress;
    private bool _nodeMenuOpen;
    private Func<bool>? _menuSelectionValid;

    private NodeHit? CurveHit(CurveSelection part, CurveObject? curve)
    {
        if(part.Spline < 0 || part.Point < 0) return null;
        Guid? id = curve != null
            ? curve.Splines.ElementAtOrDefault(part.Spline)?.Points.ElementAtOrDefault(part.Point)?.Id
            : _tl.ActiveTrack.Keys.OrderBy(k => k.Frame).ElementAtOrDefault(part.Point)?.Id;
        return id is Guid value ? new NodeHit(value, part, curve?.Id) : null;
    }

    private NodeHit? HoverHit()
    {
        if(_hoverNode is { } key) return new NodeHit(key.Id, null, null);
        if(_curveTool.Hover is { } part) return CurveHit(part, _curveTool.Curve);
        if(_curveTool.HoverFollow is int index && _tl.ActiveTrack.FollowCurve is { PathSpline: { } spline } curve)
            return CurveHit(new CurveSelection(curve.Splines.IndexOf(spline), index), curve);
        return null;
    }

    private void OpenNodeMenu(NodeHit hit)
    {
        if(hit.Part is { } part)
        {
            bool member = _curveTool.EditMode && _curveTool.CurveId == hit.CurveId && _curveTool.Selection.Contains(part);
            if(_curveTool.HoverFollow is int index)
            {
                if(member) _curveTool.PointTrack = _tl.ActiveTrack;
                else _curveTool.SelectFollowedPoint(_tl.ActiveTrack, index, false);
            }
            else if(!member) _curveTool.Click(part, false);
            if(hit.CurveId != null) { _tl.SelectNodes([]); Selected = null; }
            var parts = _curveTool.Selection.Select(p => CurveHit(p, _curveTool.Curve)).ToHashSet();
            var track = _tl.ActiveTrack;
            _menuSelectionValid = () => _curveTool.EditMode && track == _tl.ActiveTrack && _curveTool.CurveId == hit.CurveId
                && parts.SetEquals(_curveTool.Selection.Select(p => CurveHit(p, _curveTool.Curve)));
        }
        else if(_hoverNode is { } k)
        {
            SelectCameraNode(k, false, preserveGroup: true);
            var ids = _tl.SelectedNodes.ToHashSet();
            _menuSelectionValid = () => ids.SetEquals(_tl.SelectedNodes) && Selected?.Id == k.Id && _curveTool.Selection.Count == 0;
        }
        else return;
        ImGui.OpenPopup(NodeMenu);
    }

    private void DrawNodeMenu()
    {
        using var style = XcpStyle.PushPopup(_config.UseBrioTheme);
        _nodeMenuOpen = ImGui.BeginPopup(NodeMenu);
        if(!_nodeMenuOpen) { _menuSelectionValid = null; return; }
        if(!_clientState.IsGPosing || _menuSelectionValid?.Invoke() != true) ImGui.CloseCurrentPopup();
        else if(_curveTool.Selection.Count > 0)
        {
            int count = _curveTool.Selection.Count;
            bool points = _curveTool.Selection.All(p => p.Part == CurvePart.Point);
            string kind = points ? I18n.T("ctx.curve_points") : count == 1 ? I18n.T("ctx.curve_handle") : I18n.T("ctx.curve_selection");
            ImGui.TextDisabled(I18n.T("ctx.curve_header", kind, count));
            ImGui.Separator();
            MenuOperation(I18n.T("common.move"), GizmoEditor.Op.Translate);
            if(_curveTool.Curve != null && (points || count > 1))
            {
                MenuOperation(I18n.T("common.rotate"), GizmoEditor.Op.Rotate);
                MenuOperation(I18n.T("common.scale"), GizmoEditor.Op.Scale);
            }
            _curveTool.DrawPointContextCommands();
        }
        else if(Selected is { } k)
        {
            int count = _tl.SelectedNodes.Count;
            ImGui.TextDisabled(count == 1 ? I18n.T("ctx.camera_single", k.Frame) : I18n.T("ctx.camera_group", count));
            ImGui.Separator();
            MenuOperation(I18n.T("common.move"), GizmoEditor.Op.Translate);
            MenuOperation(I18n.T("common.rotate"), GizmoEditor.Op.Rotate, count > 1 || !Nodes.RotationLocked(k));
            if(ImGui.MenuItem(I18n.T("common.local_space"), "", _gizmo.LocalSpace)) _gizmo.LocalSpace = !_gizmo.LocalSpace;
            if(ImGui.MenuItem(I18n.T("common.snap"), "", _gizmo.Snap)) _gizmo.Snap = !_gizmo.Snap;
            ImGui.Separator();
            if(count == 1)
            {
                if(ImGui.MenuItem(I18n.T("ctx.jump_to_frame", k.Frame))) Playback.SeekPlayhead(k.Frame);
                if(Nodes.CanToggleCut(k) && ImGui.MenuItem(I18n.T("ctx.hard_cut"), "", k.CutIn)) Nodes.ToggleNodeCut(k);
                if(ImGui.MenuItem(I18n.T("common.duplicate"))) Nodes.Duplicate(k);
            }
            if(ImGui.MenuItem(count == 1 ? I18n.T("common.delete") : I18n.T("ctx.delete_selected", count))) Nodes.DeleteSelectedNodes();
        }
        ImGui.EndPopup();
    }

    private void MenuOperation(string label, GizmoEditor.Op op, bool enabled = true)
    {
        if(ImGui.MenuItem(label, "", enabled && _gizmo.Enabled && _gizmo.Operation == op, enabled))
        { _gizmo.Operation = op; _gizmo.Enabled = true; }
    }

    private void PickNodeInOverlay()
    {
        // picking a node focuses the overlay window; that still counts as "the game view has focus" for Delete
        _overlayFocused = ImGui.IsWindowFocused();
        HandleShortcuts();
        _hoverNode = null; _curveTool.Hover = null; _curveTool.HoverFollow = null;
        bool rightDown = ImGui.IsMouseClicked(ImGuiMouseButton.Right);
        bool rightUp = ImGui.IsMouseReleased(ImGuiMouseButton.Right);
        bool blank = PickNodeUnderMouse(out var at, rightDown || _rightPress != null);
        bool previouslyOpen = _nodeMenuOpen;
        if(!previouslyOpen && ImGui.IsWindowHovered() && Win32.GameIsForeground())
        {
            if(rightDown) _rightPress = HoverHit();
            if(_rightPress is { } pressed)
            {
                if(ImGui.IsMouseDragging(ImGuiMouseButton.Right) || ImGui.GetIO().MouseDragMaxDistanceSqr[1] >= MathF.Pow(ImGui.GetIO().MouseDragThreshold, 2)) _rightPress = null;
                else if(rightUp && HoverHit() == pressed) OpenNodeMenu(pressed);
            }
        }
        else _rightPress = null;
        if(rightUp) _rightPress = null;
        DrawNodeMenu();
        if(previouslyOpen || _nodeMenuOpen)
        {
            _blankPress = null;
            TrackBlankClick(false);
            return;
        }
        if(GizmoBusy || ScaleWantsInput)
        {
            if(ScaleWantsInput) TrackBlankClick(false);
            return;
        }
        TrackBlankClick(blank);
        // act only once the overlay actually owns the mouse, so the click never also reaches the game
        bool clicked = ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        if(_curveTool.Hover is { } part)
        {
            ImGui.GetBackgroundDrawList().AddCircle(at, 10, 0xFFFFFFFF, 16, 2f);
            ImGui.SetTooltip(part.Spline < 0 ? I18n.T("overlay.tooltip_object_mode")
                : part.Part == CurvePart.Point ? I18n.T("overlay.tooltip_pick_point") : I18n.T("overlay.tooltip_pick_handle"));
            if(clicked)
            {
                _curveTool.Click(part, _config.Shortcuts.Held(Shortcut.Select));
                // a user curve's points replace the camera node selection (node path points are camera nodes)
                if(_curveTool.Curve != null) { _tl.SelectNodes([]); Selected = null; }
            }
            return;
        }
        if(_curveTool.HoverFollow is int point)
        {
            ImGui.GetBackgroundDrawList().AddCircle(at, 10, 0xFFFFFFFF, 16, 2f);
            var track = _tl.ActiveTrack;
            bool anchored = track.FollowCurve?.PathSpline is { } spline && point < spline.Points.Count
                && track.FollowPath!.TimeAnchors.ContainsKey(spline.Points[point].Id);
            ImGui.SetTooltip(I18n.T("overlay.tooltip_pick_follow_point", track.FollowCurve?.Name ?? "", point + 1,
                anchored ? I18n.T("anchor.timeline") : I18n.T("anchor.camera")));
            if(clicked)
            {
                _curveTool.SelectFollowedPoint(track, point, _config.Shortcuts.Held(Shortcut.Select));
                _tl.SelectNodes([]); Selected = null;
            }
            return;
        }
        if(_hoverNode is not { } k) return;
        ImGui.GetBackgroundDrawList().AddCircle(at, 10, 0xFFFFFFFF, 16, 2f);
        ImGui.SetTooltip(I18n.T("overlay.tooltip_pick_camera"));
        if(!clicked) return;
        SelectCameraNode(k, _config.Shortcuts.Held(Shortcut.Select));
    }

    private void SelectCameraNode(Keyframe k, bool additive, bool preserveGroup = false)
    {
        _curveTool.ClearSelection();
        if(preserveGroup && _tl.SelectedNodes.Contains(k.Id)) Selected = k;
        else if(additive)
        {
            if(_tl.SelectedNodes.Count == 0 && Selected is { } primary) _tl.SelectNodes([primary.Id]);
            _tl.ToggleNode(k.Id);
            Selected = _tl.SelectedNodes.Contains(k.Id) ? k : null;
        }
        else { _tl.SelectNodes([k.Id]); Selected = k; }
        if(_tl.TrackOf(k) is { } owner) _tl.ActiveTrackIndex = _tl.Tracks.IndexOf(owner);
    }

    /// <summary>Sets <see cref="_hoverNode"/>; returns true when the mouse is over empty game space
    /// (no node, gizmo or ImGui window).</summary>
    private bool PickNodeUnderMouse(out Vector2 at, bool rightPicking)
    {
        at = default;
        if(!_clientState.IsGPosing || GizmoBusy && (!rightPicking || _gizmo.IsUsing)) return false;
        // another ImGui window (this panel, Brio, ...) under the mouse keeps the click
        if(ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsWindowHovered()) return false;
        var mouse = ImGui.GetIO().MousePos;
        float best = 12f * 12f;
        // camera nodes, the followed curve's points and the curve edit cage are picked together: nearest wins
        foreach(var (part, screen) in _curveTool.Candidates)
        {
            float d = Vector2.DistanceSquared(screen, mouse);
            if(d <= best) { best = d; _curveTool.Hover = part; at = screen; }
        }
        foreach(var (point, screen) in _curveTool.FollowCandidates)
        {
            float d = Vector2.DistanceSquared(screen, mouse);
            if(d < best) { best = d; _curveTool.Hover = null; _curveTool.HoverFollow = point; at = screen; }
        }
        foreach(var (key, screen) in _overlay.NodeScreens)
        {
            float d = Vector2.DistanceSquared(screen, mouse);
            bool replacesNodePathPoint = _curveTool.Curve == null && _curveTool.Hover?.Part == CurvePart.Point && d <= best + 0.5f;
            if(d < best || replacesNodePathPoint) { best = d; _curveTool.Hover = null; _curveTool.HoverFollow = null; _hoverNode = key; at = screen; }
        }
        return _hoverNode == null && _curveTool.Hover == null && _curveTool.HoverFollow == null;
    }

    private bool _lmbWasDown;
    private Win32.Point? _blankPress;

    /// <summary>A short left click on empty game space clears the selection. The game owns the mouse there,
    /// so ImGui does not reliably see the click; the button and cursor are read from Windows instead. The game
    /// still receives the click, and dragging to rotate the camera (cursor moves) does not deselect.</summary>
    private void TrackBlankClick(bool blank)
    {
        bool down = Win32.GameIsForeground() && (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
        Win32.GetCursorPos(out var cur);
        if(down && !_lmbWasDown) _blankPress = blank ? cur : null;
        else if(_blankPress is { } p)
        {
            int dx = cur.X - p.X, dy = cur.Y - p.Y;
            if(dx * dx + dy * dy > 16) _blankPress = null;
            else if(!down)
            {
                _curveTool.ClearSelection();
                _tl.SelectNodes([]); Selected = null;
                _blankPress = null;
            }
        }
        _lmbWasDown = down;
    }

    private static class Win32
    {
        public struct Point { public int X, Y; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        public static bool GameIsForeground()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            return pid == (uint)Environment.ProcessId;
        }
    }

    private Quaternion? _groupDragRotation;
    private bool _spaceScopeProject;
    private bool _spacePreserveWorld;
    private bool _spaceCenterOnActor;
    private Vector3 _overallRotDrag;
    private CamTimeline.EditBaseline? _overallRotBaseline;
    private Vector3 _overallRotPivot;
    private bool _overallRotInWorld;
    private bool _overallRotScopeProject;
    private bool _overallRotSnapshotted;

    public void DrawOverlay()
    {
        if(!_clientState.IsGPosing || !ImGui.IsMouseDown(ImGuiMouseButton.Left) || _curveTool.OwnsGizmo || _tl.SelectedNodes.Count < 2)
            _groupDragRotation = null;
        float? previewFrame = _comp != null && !_session.LookThrough && (Playback.FollowPlayhead || _tl.Playhead != _tl.FirstFrame)
            ? _tl.Playhead : null;
        float? syncFrame = _comp != null && _sync.PlayheadSec is float sec ? _comp.FirstFrame + sec * _tl.Fps : null;
        _overlay.Draw(_comp, _tl, previewFrame, syncFrame, Selected);
        if(_clientState.IsGPosing) _curveTool.DrawScene();
        bool menuWasOpen = _nodeMenuOpen;
        PickNodeInOverlay();
        if(menuWasOpen || _nodeMenuOpen) return;
        if(_curveTool.OwnsGizmo)
        {
            // the last selection was curve points / handles (or a curve in object mode): the gizmo edits the curve
            if(_clientState.IsGPosing) _curveTool.DrawGizmo();
            return;
        }

        var sel = Selected;
        var group = Nodes.SelectedGroup();
        if(group.Count > 1 && _clientState.IsGPosing)
        {
            var firstTrack = _tl.TrackOf(group[0]);
            bool sameSpace = firstTrack != null && group.All(k => _tl.TrackOf(k)?.Space.SameSpace(firstTrack.Space) == true);
            if(sameSpace)
            {
                if(!Nodes.TryBasis(firstTrack, out var sharedBasis)) return;
                var center = CameraNodeEditor.GroupCenter(group);
                var basis = _groupDragRotation ?? (sel ?? group[0]).Rot;
                var proxy = new Keyframe { Pos = center, Rot = basis };
                bool changed = _gizmo.Draw(proxy, sharedBasis.Pos, sharedBasis.Rot);
                _groupDragRotation = _gizmo.IsUsing ? proxy.Rot : null;
                if(_gizmo.DragStarted) _tl.Snapshot();
                if(changed && _gizmo.Operation == GizmoEditor.Op.Rotate)
                {
                    var delta = Quaternion.Normalize(proxy.Rot * Quaternion.Inverse(basis));
                    Nodes.RotateGroup(group, center, delta);
                }
                else if(changed) Nodes.MoveGroup(group, proxy.Pos - center);
            }
            else
            {
                if(group.Any(k => !Nodes.TryBasis(_tl.TrackOf(k), out _))) return;
                var worldCenter = Nodes.GroupWorldCenter(group);
                var primary = sel ?? group[0];
                Nodes.TryBasis(_tl.TrackOf(primary), out var primaryBasis);
                var basis = _groupDragRotation ?? primaryBasis.ToWorldRotation(primary.Rot);
                var proxy = new Keyframe { Pos = worldCenter, Rot = basis };
                bool changed = _gizmo.Draw(proxy, Vector3.Zero, Quaternion.Identity);
                _groupDragRotation = _gizmo.IsUsing ? proxy.Rot : null;
                if(_gizmo.DragStarted) _tl.Snapshot();
                if(changed && _gizmo.Operation == GizmoEditor.Op.Rotate)
                {
                    var delta = Quaternion.Normalize(proxy.Rot * Quaternion.Inverse(basis));
                    Nodes.RotateGroupWorld(group, worldCenter, delta);
                }
                else if(changed) Nodes.MoveGroupWorld(group, proxy.Pos - worldCenter);
            }
            if(_gizmo.IsUsing && _gizmo.Limited)
                _session.SetStatus(I18n.T("status.gizmo_limited", $"{GizmoEditor.MaxRange:0}"), true);
            return;
        }
        if(sel != null && _clientState.IsGPosing)
        {
            var owner = _tl.TrackOf(sel);
            if(!Nodes.TryBasis(owner, out var spaceBasis)) return;
            Nodes.RefreshNodePose(sel);
            var prePos = sel.Pos;
            var preRot = sel.Rot;
            // a tracking constraint owns the rotation: the gizmo only moves the node
            var userOp = _gizmo.Operation;
            if(Nodes.RotationLocked(sel) && userOp == GizmoEditor.Op.Rotate) _gizmo.Operation = GizmoEditor.Op.Translate;
            bool changed = _gizmo.Draw(sel, spaceBasis.Pos, spaceBasis.Rot);
            bool translated = _gizmo.Operation == GizmoEditor.Op.Translate, rotated = _gizmo.Operation == GizmoEditor.Op.Rotate;
            _gizmo.Operation = userOp;
            if(_gizmo.DragStarted)
            {
                // snapshot the pose from before this drag, then re-apply the first frame of the drag
                var newPos = sel.Pos; var newRot = sel.Rot;
                sel.Pos = prePos; sel.Rot = preRot;
                _tl.Snapshot();
                sel.Pos = newPos; sel.Rot = newRot;
            }
            if(changed) Nodes.WriteNodePose(sel, translated, rotated, false);
            if(_gizmo.IsUsing && _gizmo.Limited)
                _session.SetStatus(I18n.T("status.gizmo_limited", $"{GizmoEditor.MaxRange:0}"), true);
        }
    }

    // ------------------------------------------------------------------ UI

    public override void Draw()
    {
        _lastDrawnFrame = ImGui.GetFrameCount();
        bool gpose = _clientState.IsGPosing;
        bool brio = _config.UseBrioTheme;
        float s = XcpStyle.Scale;

        HandleShortcuts(ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows));
        if(_seenSelection != _tl.SelectionRevision)
        {
            _seenSelection = _tl.SelectionRevision;
            if(_tl.SelectedNodes.Count == 0) Selected = null;
        }

        // ---- Unified Brio/Blender Header Bar ----
        DrawHeaderBar(gpose, brio);

        if(!gpose)
        {
            UiWidgets.Icon(FontAwesomeIcon.ExclamationTriangle, XcpStyle.Warning);
            ImGui.SameLine(0, 5f * s);
            ImGui.TextColored(XcpStyle.Warning, I18n.T("topbar.not_gpose_warn"));
        }

        // ---- Main Split Body: Left Workspace + Right Collapsible N-Panel ----
        float footerH = ImGui.GetFrameHeight() + 8f * s;
        float bodyH = MathF.Max(200f * s, ImGui.GetContentRegionAvail().Y - footerH);
        float availW = ImGui.GetContentRegionAvail().X;

        if(_config.SidebarOpen)
        {
            float sideW = Math.Clamp(_config.SidebarWidth * s, 240f * s, MathF.Max(250f * s, availW * 0.45f));
            float splitW = 6f * s;
            float leftW = MathF.Max(320f * s, availW - sideW - splitW - 4f * s);

            if(ImGui.BeginChild("##main_left", new Vector2(leftW, bodyH), false))
                DrawActiveWorkspace(gpose, brio);
            ImGui.EndChild();

            ImGui.SameLine(0, 2f * s);
            float unscaled = _config.SidebarWidth;
            if(UiWidgets.VerticalSplitter("##npanel_split", bodyH, ref unscaled, 240f, MathF.Max(260f, availW / s * 0.45f), brio))
            {
                _config.SidebarWidth = unscaled;
                _sidebarResizing = true;
            }
            if(_sidebarResizing && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _sidebarResizing = false;
                SaveConfig();
            }

            ImGui.SameLine(0, 2f * s);
            if(ImGui.BeginChild("##main_sidebar", new Vector2(0, bodyH), false))
                DrawSidebar(gpose, brio);
            ImGui.EndChild();
        }
        else
        {
            if(ImGui.BeginChild("##main_left", new Vector2(0, bodyH), false))
                DrawActiveWorkspace(gpose, brio);
            ImGui.EndChild();
        }

        // ---- Compact Bottom Status Strip ----
        DrawStatusBar(gpose, brio);

        // ---- Standalone Import Preview Modal ----
        DrawImportModal(brio);
    }

    private void DrawHeaderBar(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        float h = ImGui.GetFrameHeight();
        float iconW = MathF.Max(h, 24f * s);
        var sq = new Vector2(iconW, h);

        // Left: File dropdown + Undo / Redo
        if(UiWidgets.IconTextButton("hdr_file", FontAwesomeIcon.FolderOpen, I18n.T("topbar.file"),
            I18n.T("topbar.file_tip"), brioTheme: brio, dropdownCaret: true))
            ImGui.OpenPopup("##xcp_file_menu");

        if(ImGui.BeginPopup("##xcp_file_menu"))
        {
            DrawFileMenuItems();
            ImGui.EndPopup();
        }

        ImGui.SameLine(0, 4f * s);
        ImGui.BeginDisabled(!_tl.CanUndo);
        if(UiWidgets.IconButton("hdr_undo", FontAwesomeIcon.Reply, I18n.T("common.undo"), sq, subtle: true, brioTheme: brio))
            _session.RestoreHistory(redo: false);
        ImGui.EndDisabled();

        ImGui.SameLine(0, 2f * s);
        ImGui.BeginDisabled(!_tl.CanRedo);
        if(UiWidgets.IconButton("hdr_redo", FontAwesomeIcon.Share, I18n.T("common.redo"), sq, subtle: true, brioTheme: brio))
            _session.RestoreHistory(redo: true);
        ImGui.EndDisabled();

        // Divider + Primary Workspace Tabs (Paths / Constraints / Brio Sync open as standalone floating windows)
        ImGui.SameLine(0, 8f * s);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("|");

        void PrimaryTab(MainTab tab, string label, string tip)
        {
            ImGui.SameLine(0, 3f * s);
            bool active = _activeTab == tab;
            if(UiWidgets.TogglePill($"tab_{tab}", label, active, tip, brioTheme: brio))
                _activeTab = tab;
        }
        PrimaryTab(MainTab.Timeline, I18n.T("topbar.tab_timeline"), I18n.T("topbar.tab_timeline_tip"));
        PrimaryTab(MainTab.Graph, I18n.T("topbar.tab_graph"), I18n.T("topbar.tab_graph_tip"));

        // Right cluster: Live Preview + Mini Timeline + Viewport Toolbar + Settings + Sidebar toggle
        string previewLabel = I18n.T("topbar.live_preview");
        float previewW = ImGui.CalcTextSize(previewLabel).X + 34f * s;
        float rightW = previewW + (iconW + 3f * s) * 4f + 4f * s;

        ImGui.SameLine(0, 8f * s);
        float availRight = ImGui.GetContentRegionAvail().X;
        if(availRight > rightW) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + availRight - rightW);

        ImGui.BeginDisabled(!_session.CanLookThrough);
        if(UiWidgets.TogglePill("hdr_prev", previewLabel, _session.LookThrough, _session.LookThroughTooltip,
            FontAwesomeIcon.Video, new Vector2(previewW, h), XcpStyle.PreviewAmber, brio))
            _session.SetLookThrough(!_session.LookThrough);
        ImGui.EndDisabled();

        ImGui.SameLine(0, 3f * s);
        if(UiWidgets.IconButton("hdr_mini", FontAwesomeIcon.Stream,
            _config.ShowMiniTimeline
                ? (_config.HideMiniWhenMainExpanded ? I18n.T("topbar.mini_on_auto_tip") : I18n.T("topbar.mini_on_tip"))
                : I18n.T("topbar.mini_off_tip"),
            sq, active: _config.ShowMiniTimeline, subtle: !_config.ShowMiniTimeline, brioTheme: brio))
        {
            _config.ShowMiniTimeline = !_config.ShowMiniTimeline;
            SaveConfig();
        }

        ImGui.SameLine(0, 3f * s);
        if(UiWidgets.IconButton("hdr_tb", FontAwesomeIcon.Toolbox,
            _config.ShowViewportToolbar ? I18n.T("topbar.toolbar_hide_tip") : I18n.T("topbar.toolbar_show_tip"),
            sq, active: _config.ShowViewportToolbar, subtle: !_config.ShowViewportToolbar, brioTheme: brio))
            OnToggleViewportToolbar?.Invoke();

        ImGui.SameLine(0, 3f * s);
        if(UiWidgets.IconButton("hdr_cfg", FontAwesomeIcon.Cog, I18n.T("topbar.settings_tip"),
            sq, subtle: true, brioTheme: brio))
            OnOpenSettings?.Invoke();

        ImGui.SameLine(0, 3f * s);
        if(UiWidgets.IconButton("hdr_side", FontAwesomeIcon.Columns,
            _config.SidebarOpen ? I18n.T("topbar.sidebar_collapse_tip") : I18n.T("topbar.sidebar_expand_tip"),
            sq, active: _config.SidebarOpen, subtle: !_config.SidebarOpen, brioTheme: brio))
        {
            _config.SidebarOpen = !_config.SidebarOpen;
            SaveConfig();
        }

        ImGui.Separator();
        ImGui.Spacing();
    }

    private void DrawActiveWorkspace(bool gpose, bool brio)
    {
        if(_activeTab == MainTab.Timeline) DrawTimelineTab(gpose, brio);
        else DrawGraphTab(brio);
    }

    // ---------------- Right Collapsible N-Panel ----------------

    private void DrawSidebar(bool gpose, bool brio)
    {
        DrawViewportGizmoCard(brio);
        ImGui.Spacing();
        DrawReferenceSpaceCard(gpose, brio);
        ImGui.Spacing();
        DrawInspectorCard(gpose, brio);
        ImGui.Spacing();
        using(UiWidgets.Card("np_paths", brio))
            _curveTool.DrawSidebarSummary(gpose, brio, IsPathWindowOpen?.Invoke() == true, () => SetPathWindowOpen?.Invoke(null));
        ImGui.Spacing();
        using(UiWidgets.Card("np_constraints", brio))
            _constraints.DrawSummary(_tl.ActiveTrack, brio, IsConstraintsWindowOpen?.Invoke() == true, open => SetConstraintsWindowOpen?.Invoke(open));
        ImGui.Spacing();
        DrawBrioSidebarCard(brio);
    }

    private void DrawReferenceSpaceCard(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        using var card = UiWidgets.Card("np_space", brio);
        UiWidgets.SectionHeader(I18n.T("space.card_title"), brio, FontAwesomeIcon.Globe, I18n.T("space.card_help"));

        float availW = UiWidgets.InnerAvailWidth;
        int scope = _spaceScopeProject ? 1 : 0;
        if(UiWidgets.Segmented("space_scope", ref scope,
            [I18n.T("space.scope_track"), I18n.T("space.scope_project")], brio, availW,
            [I18n.T("space.scope_track_tip"), I18n.T("space.scope_project_tip")]))
            _spaceScopeProject = scope == 1;

        var activeTrack = _tl.ActiveTrack;
        var activeSpace = activeTrack.Space;
        bool projectUniform = _tl.Tracks.All(t => t.Space.SameSpace(activeSpace)) &&
            _tl.Curves.All(c => c.Space.SameSpace(activeSpace));
        bool mixed = _spaceScopeProject && !projectUniform;

        void ApplySpace(CameraSpace target)
        {
            if(_spaceScopeProject) Nodes.SwitchProjectSpace(target, _spacePreserveWorld, _spaceCenterOnActor);
            else Nodes.SwitchTrackSpace(activeTrack, target, _spacePreserveWorld, _spaceCenterOnActor);
        }

        ImGui.Spacing();
        int mode = mixed ? -1 : (activeSpace.IsActor ? 1 : 0);
        if(UiWidgets.Segmented("space_mode", ref mode,
            [I18n.T("space.world"), I18n.T("space.actor")], brio, availW,
            [I18n.T("space.world_tip"), I18n.T("space.actor_tip")]))
        {
            if(mode == 0) ApplySpace(CameraSpace.World());
            else ApplySpace(activeSpace.IsActor ? activeSpace.Clone() : CameraSpace.Actor());
        }

        if(mixed)
        {
            ImGui.Spacing();
            UiWidgets.StatusDot(XcpStyle.Info, I18n.T("space.status_mixed"));
        }

        bool showActorOptions = activeSpace.IsActor || mixed;
        if(!showActorOptions)
        {
            ImGui.Spacing();
            if(UiWidgets.TogglePill("sp_center_bind", I18n.T("space.center_on_bind"), _spaceCenterOnActor,
                I18n.T("space.center_on_bind_tip"), FontAwesomeIcon.Crosshairs, new Vector2(availW, 0), brioTheme: brio))
                _spaceCenterOnActor = !_spaceCenterOnActor;
        }
        else
        {
            ImGui.Spacing();
            bool followRot = activeSpace.IsActor ? activeSpace.FollowRotation : true;
            string actorLabel = activeSpace.IsActor ? CameraComposition.SpaceLabel(activeSpace) : I18n.T("brio.actor_current_gpose");
            ImGui.SetNextItemWidth(availW);
            if(ImGui.BeginCombo("##space_actor", actorLabel))
            {
                bool isGposeTarget = activeSpace.IsActor && string.IsNullOrEmpty(activeSpace.TargetName);
                if(ImGui.Selectable($"{I18n.T("brio.actor_current_gpose")}##sp_gpose", isGposeTarget))
                    ApplySpace(CameraSpace.Actor("", -1, followRot));
                foreach(var (index, name) in _bones.Characters())
                {
                    bool selected = activeSpace.IsActor && activeSpace.TargetName == name &&
                        (activeSpace.TargetIndex < 0 || activeSpace.TargetIndex == index);
                    if(ImGui.Selectable($"{name}##sp_{index}", selected))
                        ApplySpace(CameraSpace.Actor(name, index, followRot));
                }
                ImGui.EndCombo();
            }
            UiWidgets.Tooltip(I18n.T("space.actor_picker_tip"));

            ImGui.Spacing();
            float halfW = MathF.Max(64f * s, (availW - 4f * s) * 0.5f);
            var cell = new Vector2(halfW, 0);
            if(UiWidgets.TogglePill("sp_rot", I18n.T("space.follow_rot"), followRot,
                I18n.T("space.follow_rot_tip"), size: cell, brioTheme: brio))
            {
                var next = activeSpace.IsActor ? activeSpace.Clone() : CameraSpace.Actor();
                next.FollowRotation = !followRot;
                ApplySpace(next);
            }
            ImGui.SameLine(0, 4f * s);
            if(UiWidgets.TogglePill("sp_keep_w", I18n.T("space.preserve_world"), _spacePreserveWorld,
                I18n.T("space.preserve_world_tip"), size: cell, brioTheme: brio))
                _spacePreserveWorld = !_spacePreserveWorld;

            if(gpose && activeSpace.IsActor && _bones.Resolve(activeSpace) == null)
            {
                ImGui.Spacing();
                UiWidgets.StatusDot(XcpStyle.Warning, I18n.T("space.actor_unavailable", CameraComposition.SpaceLabel(activeSpace)));
            }
        }

        // ---- Overall position & rotation offset for the selected scope (Current Track / Whole Project) ----
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        bool hasCenter = Nodes.TryGetScopeCenter(_spaceScopeProject, out var scopeCenter, out bool isWorldDisplay, out bool missingActor);
        string posLbl = I18n.T("space.overall_pos");
        string rotLbl = I18n.T("space.overall_rot");
        float overallLblW = MathF.Max(ImGui.CalcTextSize(posLbl).X, ImGui.CalcTextSize(rotLbl).X);
        float overallFieldW = MathF.Max(100f * s, availW - overallLblW - 14f * s);
        ImGui.SetNextItemWidth(overallFieldW);
        ImGui.BeginDisabled(!hasCenter || (isWorldDisplay && missingActor));
        var editedCenter = scopeCenter;
        bool moved = ImGui.DragFloat3($"{posLbl}##sp_overall_pos", ref editedCenter, 0.01f);
        if(ImGui.IsItemActivated()) _tl.Snapshot();
        if(moved) Nodes.TranslateScope(_spaceScopeProject, editedCenter - scopeCenter, deltaInWorld: isWorldDisplay, snapshot: false);
        ImGui.EndDisabled();
        UiWidgets.Tooltip(!hasCenter
            ? I18n.T("space.overall_pos_empty_tip")
            : isWorldDisplay
                ? I18n.T(_spaceScopeProject ? "space.overall_pos_world_project_tip" : "space.overall_pos_world_track_tip")
                : I18n.T(_spaceScopeProject ? "space.overall_pos_actor_project_tip" : "space.overall_pos_actor_track_tip"));

        ImGui.SetNextItemWidth(overallFieldW);
        ImGui.BeginDisabled(!hasCenter || (isWorldDisplay && missingActor));
        bool rotated = ImGui.DragFloat3($"{rotLbl}##sp_overall_rot", ref _overallRotDrag, 0.25f, float.MinValue, float.MaxValue, "%.1f");
        if(ImGui.IsItemActivated())
        {
            _overallRotDrag = Vector3.Zero;
            _overallRotBaseline = _tl.CaptureEditBaseline();
            _overallRotPivot = scopeCenter;
            _overallRotInWorld = isWorldDisplay;
            _overallRotScopeProject = _spaceScopeProject;
            _overallRotSnapshotted = false;
        }
        if(rotated && _overallRotBaseline != null)
        {
            if(!_overallRotSnapshotted) { _tl.Snapshot(); _overallRotSnapshotted = true; }
            _tl.RestoreEditBaseline(_overallRotBaseline);
            var q = EulerDegToQuat(_overallRotDrag);
            if(MathF.Abs(Quaternion.Dot(q, Quaternion.Identity)) < 1f - 1e-7f)
                Nodes.RotateScope(_overallRotScopeProject, _overallRotPivot, q, inWorld: _overallRotInWorld, snapshot: false);
            else if(Selected is { } sel)
                Nodes.RefreshNodePose(sel);
        }
        if(ImGui.IsItemDeactivated() || (!ImGui.IsItemActive() && _overallRotBaseline != null))
        {
            _overallRotBaseline = null;
            _overallRotDrag = Vector3.Zero;
            _overallRotSnapshotted = false;
        }
        ImGui.EndDisabled();
        UiWidgets.Tooltip(!hasCenter
            ? I18n.T("space.overall_rot_empty_tip")
            : isWorldDisplay
                ? I18n.T(_spaceScopeProject ? "space.overall_rot_world_project_tip" : "space.overall_rot_world_track_tip")
                : I18n.T(_spaceScopeProject ? "space.overall_rot_actor_project_tip" : "space.overall_rot_actor_track_tip"));

        bool canCenterActor = _spaceScopeProject
            ? _tl.Tracks.Any(t => t.Space.IsActor) || _tl.Curves.Any(c => c.Space.IsActor)
            : activeSpace.IsActor;
        if(canCenterActor)
        {
            ImGui.Spacing();
            ImGui.BeginDisabled(!hasCenter || missingActor);
            if(UiWidgets.IconTextButton("sp_center_now", FontAwesomeIcon.Crosshairs, I18n.T("space.center_now"),
                I18n.T(_spaceScopeProject ? "space.center_now_project_tip" : "space.center_now_track_tip"),
                size: new Vector2(availW, 0), brioTheme: brio))
                Nodes.CenterScopeOnActor(_spaceScopeProject);
            ImGui.EndDisabled();
        }
    }

    private void DrawBrioSidebarCard(bool brio)
    {
        using var card = UiWidgets.Card("np_brio", brio);
        bool winOpen = IsBrioWindowOpen?.Invoke() == true;
        if(UiWidgets.SectionHeaderAction(I18n.T("brio.sidebar_title"), FontAwesomeIcon.ExternalLinkAlt, "goto_brio",
            winOpen ? I18n.T("brio.sidebar_close_tip") : I18n.T("brio.sidebar_open_tip"),
            winOpen, brio, FontAwesomeIcon.Link))
            SetBrioWindowOpen?.Invoke(null);

        DrawBrioSyncContent(brio, compact: true);
        if(_sync.Bound)
        {
            ImGui.Spacing();
            UiWidgets.StatusDot(XcpStyle.Info, _sync.Status);
        }
    }

    private void DrawViewportGizmoCard(bool brio)
    {
        float s = XcpStyle.Scale;
        using var card = UiWidgets.Card("np_gizmo", brio);

        if(UiWidgets.SectionHeaderAction(I18n.T("sidebar.gizmo_title"),
            _gizmo.LocalSpace ? FontAwesomeIcon.Cube : FontAwesomeIcon.Globe,
            "np_space",
            _gizmo.LocalSpace ? I18n.T("toolbar.space_local_tip") : I18n.T("toolbar.space_world_tip"),
            _gizmo.LocalSpace, brio, FontAwesomeIcon.Crosshairs, _gizmo.LocalSpace ? I18n.T("common.local") : I18n.T("common.world")))
            _gizmo.LocalSpace = !_gizmo.LocalSpace;

        bool curveTarget = _curveTool.OwnsGizmo;
        bool rotateLocked = GizmoRotateLocked;
        if(!curveTarget && _gizmo.Operation == GizmoEditor.Op.Scale)
            _gizmo.Operation = GizmoEditor.Op.Translate;

        float gap = 3f * s;
        float btnW = MathF.Max(28f * s, (UiWidgets.InnerAvailWidth - gap * 4f) / 5f);
        var btnSz = new Vector2(btnW, 26f * s);

        if(UiWidgets.IconButton("np_ov", _overlay.Enabled ? FontAwesomeIcon.Eye : FontAwesomeIcon.EyeSlash,
            _overlay.Enabled ? I18n.T("sidebar.gizmo_overlay_on") : I18n.T("sidebar.gizmo_overlay_off"), btnSz, active: _overlay.Enabled, brioTheme: brio))
        { _overlay.Enabled = !_overlay.Enabled; SaveConfig(); }

        ImGui.SameLine(0, gap);
        if(UiWidgets.IconButton("np_giz", FontAwesomeIcon.Crosshairs,
            _gizmo.Enabled ? I18n.T("sidebar.gizmo_on") : I18n.T("sidebar.gizmo_off"), btnSz, active: _gizmo.Enabled, brioTheme: brio))
            _gizmo.Enabled = !_gizmo.Enabled;

        ImGui.BeginDisabled(!_gizmo.Enabled);

        ImGui.SameLine(0, gap);
        if(UiWidgets.IconButton("np_tr", FontAwesomeIcon.ArrowsUpDownLeftRight, I18n.T("toolbar.op_translate"),
            btnSz, active: _gizmo.Enabled && _gizmo.Operation == GizmoEditor.Op.Translate, brioTheme: brio))
            _gizmo.Operation = GizmoEditor.Op.Translate;

        ImGui.SameLine(0, gap);
        ImGui.BeginDisabled(rotateLocked);
        if(UiWidgets.IconButton("np_rot", FontAwesomeIcon.ArrowsSpin,
            rotateLocked ? I18n.T("sidebar.gizmo_rotate_locked") : I18n.T("toolbar.op_rotate"),
            btnSz, active: _gizmo.Enabled && _gizmo.Operation == GizmoEditor.Op.Rotate && !rotateLocked, brioTheme: brio))
            _gizmo.Operation = GizmoEditor.Op.Rotate;
        ImGui.EndDisabled();

        ImGui.SameLine(0, gap);
        ImGui.BeginDisabled(!curveTarget);
        if(UiWidgets.IconButton("np_sc", FontAwesomeIcon.ExpandAlt,
            curveTarget ? I18n.T("toolbar.op_scale") : I18n.T("toolbar.op_scale_curve_only"),
            btnSz, active: _gizmo.Enabled && curveTarget && _gizmo.Operation == GizmoEditor.Op.Scale, brioTheme: brio))
            _gizmo.Operation = GizmoEditor.Op.Scale;
        ImGui.EndDisabled();

        ImGui.Spacing();

        if(UiWidgets.TogglePill("np_snap", I18n.T("common.snap"), _gizmo.Snap, I18n.T("sidebar.gizmo_snap_tip"), FontAwesomeIcon.Magnet, brioTheme: brio))
            _gizmo.Snap = !_gizmo.Snap;

        if(_gizmo.Snap)
        {
            ImGui.SameLine(0, 4f * s);
            ImGui.SetNextItemWidth(76f * s);
            if(_gizmo.Operation == GizmoEditor.Op.Translate)
                ImGui.DragFloat("##snapT", ref _gizmo.SnapTranslate, 0.01f, 0.01f, 5f, "%.2f m");
            else
                ImGui.DragFloat("##snapR", ref _gizmo.SnapRotateDeg, 0.5f, 0.5f, 90f, "%.1f°");
        }
        ImGui.EndDisabled();

        ImGui.SameLine(0, 6f * s);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(curveTarget ? I18n.T("sidebar.gizmo_target_curve") : I18n.T("sidebar.gizmo_target_camera"));
        UiWidgets.Tooltip(I18n.T("sidebar.gizmo_target_tip"));
    }

    private void DrawInspectorCard(bool gpose, bool brio)
    {
        using var card = UiWidgets.Card("np_inspector", brio);
        DrawInspector(gpose, brio);
    }

    private void DrawStatusBar(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        ImGui.Separator();

        // Left: Brio connection & source pill
        var dotCol = _brio.IsConnected ? (Playback.SourceAvailable ? XcpStyle.Success : XcpStyle.Warning) : XcpStyle.Warning;
        string connText = !_brio.IsConnected ? I18n.T("status.brio_disconnected")
            : Playback.Source == PlaybackSource.Vivacity ? I18n.T("status.brio_vivacity", _tl.Fps)
            : I18n.T("status.brio_anim", _tl.Fps);
        UiWidgets.StatusDot(dotCol, connText, I18n.T("status.brio_pill_tip"));

        // Middle: Status message or live preview indicator
        ImGui.SameLine(0, 12f * s);
        ImGui.TextDisabled("|");
        ImGui.SameLine(0, 8f * s);

        if(!string.IsNullOrEmpty(_session.Status))
        {
            ImGui.TextColored(_session.StatusIsError ? XcpStyle.Danger : XcpStyle.Success, _session.Status);
        }
        else if(_session.LookThrough)
        {
            ImGui.TextColored(XcpStyle.PreviewAmber, I18n.T("status.live_preview_active"));
        }
        else
        {
            ImGui.TextDisabled(_tl.AllKeys.Any()
                ? I18n.T("status.summary", _tl.Tracks.Count, _tl.AllKeys.Count(), _tl.Length)
                : I18n.T("status.ready_hint"));
        }

        // Right: missing GPose target warning chip
        if(gpose && _tl.AllKeys.Any() && !CameraCapture.TryGetBase(_targets, out _, out _, out _, out _))
        {
            string warnText = I18n.T("status.no_gpose_target");
            float warnW = ImGui.CalcTextSize(warnText).X + 26f * s;
            ImGui.SameLine();
            float avail = ImGui.GetContentRegionAvail().X;
            if(avail > warnW) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + avail - warnW);
            UiWidgets.Chip("no_target_warn", warnText, XcpStyle.Warning,
                I18n.T("status.no_gpose_target_tip"));
        }
    }

    private void DrawGraphTab(bool brio)
    {
        float s = XcpStyle.Scale;
        var selected = Selected;
        if(selected != null && selected.Id != _graphNode)
        {
            _graphNode = selected.Id;
            var owner = _tl.TrackOf(selected);
            if(owner != null)
            {
                _tl.ActiveTrackIndex = _tl.Tracks.IndexOf(owner);
                _graphShot = owner.Shots.FindIndex(shot => shot.SeededNodes.Contains(selected.Id));
            }
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(I18n.T("common.track"));
        ImGui.SameLine(0, 5f * s);
        ImGui.SetNextItemWidth(140f * s);
        int trackIndex = _tl.ActiveTrackIndex;
        var trackNames = _tl.Tracks.Select(t => t.Name).ToArray();
        if(ImGui.Combo("##g_track", ref trackIndex, trackNames, trackNames.Length))
        { _tl.ActiveTrackIndex = trackIndex; _graphShot = 0; Selected = null; }

        var track = _tl.ActiveTrack;
        if(track.Shots.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled(I18n.T("graph.no_keys_hint"));
            return;
        }
        _graphShot = Math.Clamp(_graphShot, 0, track.Shots.Count - 1);

        ImGui.SameLine(0, 8f * s);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(I18n.T("common.shot"));
        ImGui.SameLine(0, 5f * s);
        ImGui.SetNextItemWidth(200f * s);
        var names = track.Shots.Select((sh, idx) => I18n.T("core.shot_name", idx + 1, sh.Start, sh.End)).ToArray();
        ImGui.Combo("##g_shot", ref _graphShot, names, names.Length);

        ImGui.Spacing();
        var shot = track.Shots[_graphShot];
        _graph.Draw(shot, _tl, _config.Shortcuts, brio);
        if(_graph.PlayheadChanged) Playback.SeekPlayhead(_tl.Playhead);
    }

    // ---------------- timeline tab ----------------

    private void DrawTimelineTab(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        float h = ImGui.GetFrameHeight();
        float iconW = MathF.Max(h, 24f * s);
        var sq = new Vector2(iconW, h);

        // ---- Row 1: Capture actions + Brio-style Transport ----
        ImGui.BeginDisabled(!gpose);
        if(UiWidgets.IconTextButton("tl_ins", FontAwesomeIcon.Plus, I18n.T("timeline.btn_insert"),
            I18n.T("timeline.btn_insert_tip"), active: gpose, brioTheme: brio))
            Nodes.CaptureAtPlayhead();
        ImGui.SameLine(0, 4f * s);
        if(UiWidgets.IconTextButton("tl_app", FontAwesomeIcon.PlusCircle, I18n.T("timeline.btn_append"),
            I18n.T("timeline.btn_append_tip", Nodes.AppendGapFrames), brioTheme: brio))
        {
            if(Nodes.CaptureAppend() is { } added) _tlw.EnsureVisible(added.Frame, 700);
        }
        ImGui.EndDisabled();

        ImGui.SameLine(0, 4f * s);
        if(Nodes.PlayheadCutTarget() is { } playheadCutNode)
        {
            bool canToggle = Nodes.CanToggleCut(playheadCutNode);
            ImGui.BeginDisabled(!canToggle);
            if(UiWidgets.TogglePill("tl_cut", I18n.T("ctx.hard_cut"), playheadCutNode.CutIn,
                PlayheadCutTooltip(playheadCutNode), FontAwesomeIcon.Cut,
                activeColor: XcpStyle.PreviewAmber, brioTheme: brio))
                Nodes.ToggleNodeCut(playheadCutNode);
            ImGui.EndDisabled();
        }
        else
        {
            ImGui.BeginDisabled(!gpose || _tl.Keys.Count == 0);
            if(UiWidgets.IconTextButton("tl_cut", FontAwesomeIcon.Cut, I18n.T("timeline.btn_cut"),
                I18n.T("timeline.btn_cut_tip"), brioTheme: brio))
                Nodes.CutAtPlayhead();
            ImGui.EndDisabled();
        }

        ImGui.SameLine(0, 4f * s);
        var activeSeq = _comp?.SequenceOf(_tl.ActiveTrackIndex);
        bool inPath = activeSeq != null && activeSeq.Segments.Any(seg => seg.Path != null && _tl.Playhead >= seg.Start && _tl.Playhead <= seg.End);
        ImGui.BeginDisabled(!inPath);
        if(UiWidgets.IconTextButton("tl_sample", FontAwesomeIcon.Magic, I18n.T("timeline.btn_sample"),
            inPath ? I18n.T("timeline.btn_sample_tip")
                : I18n.T("timeline.btn_sample_disabled_tip"), brioTheme: brio))
            Nodes.InsertKeyFromPath();
        ImGui.EndDisabled();

        // Transport cluster (aligned to Brio TimelineWindow)
        ImGui.SameLine(0, 12f * s);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("|");
        ImGui.SameLine(0, 8f * s);

        if(UiWidgets.IconButton("tr_first", FontAwesomeIcon.FastBackward, I18n.T("transport.first_tip"), sq, subtle: true, brioTheme: brio))
            Playback.SeekPlayhead(0);
        ImGui.SameLine(0, 2f * s);
        if(UiWidgets.IconButton("tr_prev", FontAwesomeIcon.StepBackward, I18n.T("transport.prev_tip"), sq, subtle: true, brioTheme: brio))
            _session.StepPlayhead(-1);
        ImGui.SameLine(0, 2f * s);
        if(UiWidgets.IconButton("tr_play", Playback.SourcePlaying ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
            Playback.PlayTooltip,
            sq, active: Playback.SourcePlaying, subtle: !Playback.SourcePlaying, brioTheme: brio))
            Playback.TogglePlay();
        ImGui.SameLine(0, 2f * s);
        if(UiWidgets.IconButton("tr_stop", FontAwesomeIcon.Stop, I18n.T("transport.stop_tip"), sq, subtle: true, brioTheme: brio))
            Playback.StopTransport();
        ImGui.SameLine(0, 2f * s);
        if(UiWidgets.IconButton("tr_next", FontAwesomeIcon.StepForward, I18n.T("transport.next_tip"), sq, subtle: true, brioTheme: brio))
            _session.StepPlayhead(1);
        ImGui.SameLine(0, 2f * s);
        if(UiWidgets.IconButton("tr_last", FontAwesomeIcon.FastForward, I18n.T("transport.last_tip", _tl.Length), sq, subtle: true, brioTheme: brio))
            Playback.SeekPlayhead(_tl.Length);
        ImGui.SameLine(0, 4f * s);
        bool loop = Playback.CurrentLoop;
        if(UiWidgets.IconButton("tr_loop", FontAwesomeIcon.Retweet, loop ? I18n.T("transport.loop_on_tip") : I18n.T("transport.loop_off_tip"),
            sq, active: loop, subtle: !loop, brioTheme: brio))
            _session.Try(() => Playback.SetLoop(!loop));

        // ---- Row 2: Frame / Length / FPS + Fit & Options Popup ----
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(I18n.T("common.frame"));
        ImGui.SameLine(0, 4f * s);
        ImGui.SetNextItemWidth(62f * s);
        int ph = (int)MathF.Round(_tl.Playhead);
        if(ImGui.InputInt("##tl_ph", ref ph, 0)) Playback.SeekPlayhead(ph);

        ImGui.SameLine(0, 4f * s);
        ImGui.TextDisabled("/");
        ImGui.SameLine(0, 4f * s);
        ImGui.SetNextItemWidth(66f * s);
        int len = _tl.Length;
        ImGui.BeginDisabled(Playback.LengthFromAnimation);
        if(ImGui.InputInt("##tl_len", ref len, 0)) Playback.SetTimelineLength(Math.Max(len, Math.Max(1, _tl.LastFrame)));
        ImGui.EndDisabled();
        UiWidgets.Tooltip(Playback.LengthFromAnimation ? I18n.T("timeline.length_anim_tip")
            : Playback.LengthFromVivacity ? I18n.T("timeline.length_vivacity_tip")
            : I18n.T("timeline.length_manual_tip"));

        ImGui.SameLine(0, 6f * s);
        ImGui.TextDisabled($"({_tl.Playhead / _tl.Fps:0.00}s)");

        ImGui.SameLine(0, 10f * s);
        if(Playback.Source == PlaybackSource.Vivacity && Playback.SyncFps && _brio.IsConnected)
            UiWidgets.Chip("tl_fps_chip", $"{_tl.Fps} fps · Brio", XcpStyle.Info, I18n.T("timeline.fps_brio_tip"));
        else
        {
            ImGui.SetNextItemWidth(54f * s);
            int fps = _tl.Fps;
            if(ImGui.InputInt("fps##tl_fps", ref fps, 0)) _session.Try(() => _tl.SetFps(fps, snapshot: true));
        }

        // Right-aligned Fit + Options menu
        string fitLbl = I18n.T("common.fit_all");
        float fitW = MathF.Max(78f * s, ImGui.CalcTextSize(fitLbl).X + 32f * s);
        float rightTools = fitW + iconW + 4f * s;
        ImGui.SameLine();
        float availR = ImGui.GetContentRegionAvail().X;
        if(availR > rightTools) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + availR - rightTools);

        float timelineAreaW = ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX();
        if(UiWidgets.IconTextButton("tl_fit", FontAwesomeIcon.Expand, fitLbl, I18n.T("timeline.fit_all_tip"),
            size: new Vector2(fitW, h), brioTheme: brio))
            _tlw.FitAll(_tl, MathF.Max(300f * s, timelineAreaW));

        ImGui.SameLine(0, 3f * s);
        if(UiWidgets.IconButton("tl_more", FontAwesomeIcon.EllipsisH, I18n.T("timeline.more_tip"),
            sq, subtle: true, brioTheme: brio))
            ImGui.OpenPopup("##tl_more_opts");

        if(ImGui.BeginPopup("##tl_more_opts"))
        {
            ImGui.TextDisabled(I18n.T("timeline.more_title"));
            ImGui.Separator();
            ImGui.SetNextItemWidth(90f * s);
            int gap = Nodes.AppendGapFrames;
            if(ImGui.InputInt($"{I18n.T("timeline.append_gap")}##tl_gap", ref gap, 5))
                Nodes.AppendGapFrames = Math.Clamp(gap, 1, 10000);
            UiWidgets.Tooltip(I18n.T("timeline.append_gap_tip"));

            ImGui.SetNextItemWidth(90f * s);
            int influence = _tl.PathInfluence;
            if(ImGui.InputInt($"{I18n.T("timeline.tangent_range")}##tl_inf", ref influence)) _tl.PathInfluence = Math.Clamp(influence, 0, 50);
            UiWidgets.Tooltip(I18n.T("timeline.tangent_range_tip"));

            ImGui.Separator();
            ImGui.TextDisabled(I18n.T("timeline.usage_hint"));
            ImGui.EndPopup();
        }

        // ---- Full-height Timeline Canvas ----
        ImGui.Spacing();
        float availH = ImGui.GetContentRegionAvail().Y - 2f * s;
        _tlw.Selected = Selected;
        _tlw.Draw(_tl, _comp, _config.Shortcuts, _overlay.SpeedColors, availH, brio);
        if(_tlw.HeaderWidthChanged)
        {
            _config.TimelineHeaderWidth = _tlw.HeaderWidth;
            _headerResizing = true;
        }
        if(_headerResizing && !_tlw.HeaderResizing && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _headerResizing = false;
            SaveConfig();
        }
        Selected = _tlw.Selected;
        if(_tlw.TracksEdited)
        {
            if(Selected == null) _tlw.Selected = null;
            _session.RebuildPathIfNeeded();
        }
        if(_tlw.PlayheadChanged) Playback.SeekPlayhead(_tl.Playhead);
    }

    /// <summary>Multi-selection inspector inside the right N-Panel.</summary>
    private void DrawGroupInspector(System.Collections.Generic.IReadOnlyList<Keyframe> group, bool brio)
    {
        float s = XcpStyle.Scale;
        UiWidgets.SectionHeader(I18n.T("inspector.group_title", group.Count), brio, FontAwesomeIcon.ObjectGroup);
        ImGui.TextDisabled(I18n.T("inspector.time_range", group.Min(k => k.Frame), group.Max(k => k.Frame)));

        ImGui.Spacing();
        var firstTrack = _tl.TrackOf(group[0]);
        bool sameSpace = firstTrack != null && group.All(k => _tl.TrackOf(k)?.Space.SameSpace(firstTrack.Space) == true);
        var center = sameSpace ? CameraNodeEditor.GroupCenter(group) : Nodes.GroupWorldCenter(group);
        var pos = center;
        string ctrLbl = I18n.T("inspector.group_center");
        ImGui.SetNextItemWidth(MathF.Max(100f * s, UiWidgets.InnerAvailWidth - ImGui.CalcTextSize(ctrLbl).X - 14f * s));
        bool changed = ImGui.DragFloat3($"{ctrLbl}##grp_pos", ref pos, 0.01f);
        if(ImGui.IsItemActivated()) _tl.Snapshot();
        if(changed)
        {
            if(sameSpace) Nodes.MoveGroup(group, pos - center);
            else Nodes.MoveGroupWorld(group, pos - center);
        }
        UiWidgets.Tooltip(I18n.T("inspector.group_center_tip"));

        ImGui.Spacing();
        float halfW = MathF.Max(60f * s, (UiWidgets.InnerAvailWidth - 6f * s) * 0.5f);
        if(UiWidgets.IconTextButton("grp_clr", FontAwesomeIcon.Times, I18n.T("common.deselect"), size: new Vector2(halfW, 0), brioTheme: brio))
        { _tl.SelectNodes([]); Selected = null; }
        ImGui.SameLine(0, 6f * s);
        if(UiWidgets.DangerButton("grp_del", FontAwesomeIcon.TrashAlt, I18n.T("inspector.delete_count", group.Count), I18n.T("inspector.group_delete_tip"), new Vector2(halfW, 0), brio))
            Nodes.DeleteSelectedNodes();
    }

    private void DrawInspector(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        if(_curveTool.OwnsGizmo && _curveTool.Curve is { } curve && _curveTool.SelectedPoints() is { Count: > 0 } points)
        {
            DrawCurvePointInspector(curve, points, brio);
            return;
        }
        var k = Selected;
        if(k == null)
        {
            UiWidgets.SectionHeader(I18n.T("inspector.title"), brio, FontAwesomeIcon.SlidersH);
            ImGui.TextDisabled(!_tl.AllKeys.Any()
                ? I18n.T("inspector.empty_no_nodes")
                : I18n.T("inspector.empty_hint"));
            return;
        }
        var group = Nodes.SelectedGroup();
        if(group.Count > 1) { DrawGroupInspector(group, brio); return; }

        var owner = _tl.TrackOf(k) ?? _tl.ActiveTrack;
        int idx = owner.Keys.IndexOf(k) + 1;
        string title = _tl.Tracks.Count > 1 ? I18n.T("inspector.node_title_track", idx, owner.Name) : I18n.T("inspector.node_title", idx);
        bool ok = k.SelfCheckError < 1e-3f;
        UiWidgets.SectionHeader(title, brio, FontAwesomeIcon.Camera,
            I18n.T("inspector.node_meta_tip",
                ok ? I18n.T("inspector.self_check_pass") : I18n.T("inspector.self_check_err", $"{k.SelfCheckError:0.0e0}"),
                string.IsNullOrEmpty(k.TargetName) ? I18n.T("common.none") : k.TargetName));

        // ---- Timing row: Frame + Hold + Cut ----
        string frameShort = I18n.T("common.frame");
        string holdShort = I18n.T("inspector.hold_short");
        string cutLabel = I18n.T("ctx.hard_cut");
        float cutW = MathF.Max(60f * s, ImGui.CalcTextSize(cutLabel).X + 28f * s);
        float labelsW = ImGui.CalcTextSize(frameShort).X + ImGui.CalcTextSize(holdShort).X + 20f * s;
        float numW = MathF.Max(42f * s, (UiWidgets.InnerAvailWidth - cutW - labelsW) * 0.5f);

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(frameShort);
        ImGui.SameLine(0, 3f * s);
        ImGui.SetNextItemWidth(numW);
        int frame = k.Frame;
        if(ImGui.InputInt("##node_f", ref frame, 0))
        {
            _tl.Snapshot();
            int got = _tl.MoveKey(k, frame);
            if(got != frame) _session.SetStatus(I18n.T("status.node_move_blocked"), true);
        }

        ImGui.SameLine(0, 6f * s);
        ImGui.TextDisabled(holdShort);
        ImGui.SameLine(0, 3f * s);
        ImGui.SetNextItemWidth(numW);
        int hold = k.HoldFrames;
        if(ImGui.InputInt("##node_h", ref hold, 0))
        {
            hold = Math.Clamp(hold, 0, 100000);
            _tl.Snapshot(); k.HoldFrames = hold; _tl.Touch();
        }
        UiWidgets.Tooltip(I18n.T("inspector.hold_tip"));

        ImGui.SameLine(0, 6f * s);
        bool isFirst = !Nodes.CanToggleCut(k);
        ImGui.BeginDisabled(isFirst);
        if(UiWidgets.TogglePill("node_cut", cutLabel, k.CutIn,
            isFirst ? I18n.T("inspector.cut_first_tip") : I18n.T("inspector.cut_tip"),
            FontAwesomeIcon.Cut, new Vector2(cutW, ImGui.GetFrameHeight()), XcpStyle.PreviewAmber, brio))
            Nodes.ToggleNodeCut(k);
        ImGui.EndDisabled();

        ImGui.Spacing();
        Nodes.RefreshNodePose(k);

        // ---- Transform fields ----
        string pfLbl = I18n.T("inspector.path_factor");
        string posLbl = I18n.T("inspector.pos_m");
        string rotLbl = I18n.T("inspector.rot_deg");
        string fovLbl = I18n.T("inspector.fov_deg");
        float maxFieldLblW = MathF.Max(MathF.Max(ImGui.CalcTextSize(pfLbl).X, ImGui.CalcTextSize(posLbl).X),
            MathF.Max(ImGui.CalcTextSize(rotLbl).X, ImGui.CalcTextSize(fovLbl).X));
        float fieldW = MathF.Max(105f * s, UiWidgets.InnerAvailWidth - maxFieldLblW - 14f * s);

        var followShot = Nodes.ShotFor(k);
        if(followShot?.NodeFactor(k) is double factor)
        {
            float percent = (float)(factor * 100);
            ImGui.SetNextItemWidth(fieldW);
            bool factorChanged = ImGui.DragFloat($"{pfLbl}##nf", ref percent, 0.1f, 0f, 100f, "%.2f%%");
            if(ImGui.IsItemActivated()) _tl.Snapshot();
            if(factorChanged)
            {
                if(followShot.UsesTimeAnchors)
                {
                    if(followShot.SetAnchoredNodeFactor(k, percent / 100.0) is double target) { Nodes.MoveNodeToFrame(k, (int)Math.Round(target)); _tl.Touch(); }
                }
                else if(followShot.SetNodeFactor(k, percent / 100.0)) { Nodes.RefreshNodePose(k); _tl.Touch(); }
            }
            UiWidgets.Tooltip(followShot.UsesTimeAnchors
                ? I18n.T("inspector.path_factor_anchored_tip")
                : I18n.T("inspector.path_factor_tip"));
        }

        var pos = k.Pos;
        bool positionChanged = false;
        if(followShot?.IsFollowing != true)
        {
            ImGui.SetNextItemWidth(fieldW);
            positionChanged = ImGui.DragFloat3($"{posLbl}##np", ref pos, 0.01f);
            if(ImGui.IsItemActivated()) _tl.Snapshot();
            UiWidgets.Tooltip(owner.Space.IsActor
                ? I18n.T("space.inspector_actor_tip", CameraComposition.SpaceLabel(owner.Space))
                : I18n.T("space.inspector_world_tip"));
        }
        if(positionChanged)
        {
            var limited = Nodes.ClampForTrack(owner, pos);
            if(limited != pos) _session.SetStatus(I18n.T("status.pos_limited", $"{GizmoEditor.MaxRange:0}"), true);
            k.Pos = limited; Nodes.WriteNodePose(k, true, false, false);
        }

        var nodeShot = Nodes.ShotFor(k);
        bool rotationLocked = Nodes.RotationLocked(k), fovLocked = Nodes.FovLocked(k);
        var driven = rotationLocked || fovLocked ? Nodes.ConstrainedNodePose(k) : default;
        var drivenRot = rotationLocked && Nodes.TryBasis(owner, out var ownerBasis) ? ownerBasis.ToLocalRotation(driven.Rot) : driven.Rot;
        var euler = rotationLocked ? QuatToEulerDeg(drivenRot) : nodeShot?.NodeEuler(k) ?? QuatToEulerDeg(k.Rot);
        ImGui.SetNextItemWidth(fieldW);
        ImGui.BeginDisabled(rotationLocked);
        bool rotationChanged = ImGui.DragFloat3($"{rotLbl}##nr", ref euler, 0.25f) && !rotationLocked;
        ImGui.EndDisabled();
        if(rotationLocked) UiWidgets.Tooltip(I18n.T("inspector.rot_locked_tip"));
        if(ImGui.IsItemActivated()) _tl.Snapshot();
        if(rotationChanged)
        {
            if(nodeShot != null) _session.Try(() => { nodeShot.WriteNodeEuler(k, euler, _tl.PathInfluence); _tl.Touch(); });
            else { k.Rot = EulerDegToQuat(euler); Nodes.WriteNodePose(k, false, true, false); }
        }

        float fovDeg = (fovLocked ? driven.Fov : k.Fov) * 180f / MathF.PI;
        ImGui.SetNextItemWidth(fieldW);
        ImGui.BeginDisabled(fovLocked);
        bool fovChanged = ImGui.DragFloat($"{fovLbl}##nfov", ref fovDeg, 0.1f, 1f, 175f, "%.1f") && !fovLocked;
        ImGui.EndDisabled();
        if(fovLocked) UiWidgets.Tooltip(I18n.T("inspector.fov_locked_tip"));
        else if(_tl.TrackOf(k)?.FovDriven == true) UiWidgets.Tooltip(I18n.T("inspector.fov_base_tip"));
        if(ImGui.IsItemActivated()) _tl.Snapshot();
        if(fovChanged) { k.Fov = fovDeg * MathF.PI / 180f; Nodes.WriteNodePose(k, false, false, true); }

        if(rotationLocked)
            UiWidgets.Chip("n_locked", fovLocked ? I18n.T("inspector.locked_rot_fov") : I18n.T("inspector.locked_rot"), XcpStyle.Info);

        // ---- 2×2 Action Grid ----
        ImGui.Spacing();
        float halfW = MathF.Max(64f * s, (UiWidgets.InnerAvailWidth - 6f * s) * 0.5f);
        var actSz = new Vector2(halfW, 0);

        ImGui.BeginDisabled(!gpose);
        if(UiWidgets.IconTextButton("n_recap", FontAwesomeIcon.Camera, I18n.T("inspector.recapture"), I18n.T("inspector.recapture_tip"), size: actSz, brioTheme: brio))
            Nodes.Recapture(k);
        ImGui.EndDisabled();

        ImGui.SameLine(0, 6f * s);
        if(UiWidgets.IconTextButton("n_jump", FontAwesomeIcon.ArrowRight, I18n.T("common.jump"), I18n.T("inspector.jump_tip", k.Frame), size: actSz, brioTheme: brio))
            Playback.SeekPlayhead(k.Frame);

        if(UiWidgets.IconTextButton("n_dup", FontAwesomeIcon.Clone, I18n.T("common.duplicate"), I18n.T("inspector.duplicate_tip", Nodes.AppendGapFrames), size: actSz, brioTheme: brio))
            Nodes.Duplicate(k);

        ImGui.SameLine(0, 6f * s);
        if(UiWidgets.DangerButton("n_del", FontAwesomeIcon.TrashAlt, I18n.T("common.delete"), I18n.T("inspector.delete_node_tip"), actSz, brio))
        {
            var ids = _tl.SelectedNodes.Count > 0 ? _tl.SelectedNodes.ToHashSet() : new System.Collections.Generic.HashSet<Guid> { k.Id };
            _tl.DeleteNodes(ids); Selected = null;
        }
    }

    private static Vector3 QuatToEulerDeg(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        float sinp = 2 * (q.W * q.X - q.Y * q.Z);
        float pitch = MathF.Abs(sinp) >= 1 ? MathF.CopySign(MathF.PI / 2, sinp) : MathF.Asin(sinp);
        float yaw = MathF.Atan2(2 * (q.W * q.Y + q.X * q.Z), 1 - 2 * (q.X * q.X + q.Y * q.Y));
        float roll = MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.X * q.X + q.Z * q.Z));
        const float d = 180f / MathF.PI;
        return new Vector3(yaw * d, pitch * d, roll * d);
    }

    private static Quaternion EulerDegToQuat(Vector3 e)
    {
        const float r = MathF.PI / 180f;
        return Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(e.X * r, e.Y * r, e.Z * r));
    }

    public void SaveConfig()
    {
        _config.MovementLimit = NodeRange.MaxRange;
        _config.OverlayEnabled = _overlay.Enabled; _config.ShowPath = _overlay.ShowPath; _config.ShowFrustums = _overlay.ShowFrustums;
        _config.ShowLabels = _overlay.ShowLabels; _config.SpeedColors = _overlay.SpeedColors; _config.FrustumSize = _overlay.FrustumSize;
        _saveConfig();
    }

    // ---------------- Brio Sync Content (shared by N-Panel card & Brio secondary page) ----------------

    private void DrawBrioSyncContent(bool brio, bool compact)
    {
        float s = XcpStyle.Scale;
        UiWidgets.StatusDot(_brio.IsConnected ? XcpStyle.Success : XcpStyle.Warning, _brio.Status);
        if(_brio.Missing.Count > 0)
        {
            ImGui.SameLine();
            UiWidgets.Chip(compact ? "brio_miss_c" : "brio_miss", I18n.T("brio.missing_chip", _brio.Missing.Count), XcpStyle.Warning, string.Join("\n", _brio.Missing));
        }
        if(!_brio.IsConnected) return;

        ImGui.Spacing();
        int src = (int)Playback.Source;
        string vivLbl = I18n.T("brio.source.vivacity");
        string animLbl = I18n.T("brio.source.animation");
        if(compact)
        {
            if(UiWidgets.Segmented("brio_src_c", ref src, [vivLbl, animLbl], brio, UiWidgets.InnerAvailWidth,
                [I18n.T("brio.source.vivacity_tip"), I18n.T("brio.source.animation_tip")]))
                Playback.SetSource((PlaybackSource)src);
        }
        else
        {
            string syncLbl = I18n.T("brio.sync_source");
            float lblX = MathF.Max(72f * s, ImGui.CalcTextSize(syncLbl).X + 16f * s);
            float segW = MathF.Max(220f * s, MathF.Max(ImGui.CalcTextSize(vivLbl).X, ImGui.CalcTextSize(animLbl).X) * 2f + 28f * s);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(syncLbl);
            ImGui.SameLine(lblX);
            if(UiWidgets.Segmented("brio_src", ref src, [vivLbl, animLbl], brio, MathF.Min(segW, MathF.Max(180f * s, UiWidgets.InnerAvailWidth - lblX - 4f * s)),
                [I18n.T("brio.source.vivacity_tip"), I18n.T("brio.source.animation_tip")]))
                Playback.SetSource((PlaybackSource)src);
        }

        if(Playback.Source == PlaybackSource.Animation)
        {
            ImGui.Spacing();
            DrawAnimationActorPicker(compact);
        }

        ImGui.Spacing();
        if(Playback.Source == PlaybackSource.Vivacity)
        {
            string state = _brio.TimelineIsPlaying ? I18n.T("common.playing") : I18n.T("common.stopped");
            ImGui.TextDisabled(compact
                ? I18n.T("brio.vivacity_state_compact", state, $"{_brio.TimelineTime:0}", _brio.FrameMax, _brio.TimelineFps)
                : I18n.T("brio.vivacity_state_full", state, $"{_brio.TimelineTime:0}", _brio.FrameMax, _brio.TimelineFps));
        }
        else if(Playback.AnimationAvailable)
        {
            string state = Playback.AnimationPlaying ? I18n.T("common.playing") : I18n.T("common.paused");
            ImGui.TextDisabled(compact
                ? I18n.T("brio.anim_state_compact", state, $"{Playback.AnimationTime:0.00}", $"{Playback.AnimationDuration:0.00}", _tl.Fps)
                : I18n.T("brio.anim_state_full", Playback.ResolveAnimationActor()?.Name.TextValue ?? "", state, $"{Playback.AnimationTime:0.00}", $"{Playback.AnimationDuration:0.00}",
                    $"{Playback.AnimationTime * _tl.Fps:0}", $"{Playback.AnimationDuration * _tl.Fps:0}", _tl.Fps));
        }
        else
            ImGui.TextColored(XcpStyle.Warning, I18n.T("brio.anim_unavailable", Playback.AnimationStatus));

        ImGui.Spacing();
        if(compact)
        {
            float halfW = MathF.Max(64f * s, (UiWidgets.InnerAvailWidth - 4f * s) * 0.5f);
            var cell = new Vector2(halfW, 0);
            if(Playback.Source == PlaybackSource.Vivacity)
            {
                if(UiWidgets.TogglePill("bc_fps", I18n.T("brio.opt_fps_compact"), Playback.SyncFps,
                    I18n.T("brio.opt_fps_tip"), size: cell, brioTheme: brio))
                {
                    Playback.SyncFps = !Playback.SyncFps;
                    if(!Playback.SyncFps) _session.SetStatus(I18n.T("status.fps_sync_stopped"), false);
                }
                ImGui.SameLine(0, 4f * s);
                if(UiWidgets.TogglePill("bc_follow", I18n.T("brio.opt_follow_compact"), Playback.FollowPlayhead,
                    I18n.T("brio.opt_follow_tip", Playback.SourceName), size: cell, brioTheme: brio))
                    Playback.FollowPlayhead = !Playback.FollowPlayhead;

                if(UiWidgets.TogglePill("bc_drive", I18n.T("brio.opt_drive_compact"), Playback.DrivePlayhead,
                    I18n.T("brio.opt_drive_tip", Playback.SourceName), size: cell, brioTheme: brio))
                    Playback.DrivePlayhead = !Playback.DrivePlayhead;
                ImGui.SameLine(0, 4f * s);
                if(UiWidgets.TogglePill("bc_len", I18n.T("brio.opt_len"), Playback.SyncLength,
                    I18n.T("brio.opt_len_tip"), size: cell, brioTheme: brio))
                    Playback.SyncLength = !Playback.SyncLength;
            }
            else
            {
                if(UiWidgets.TogglePill("bc_follow", I18n.T("brio.opt_follow_compact"), Playback.FollowPlayhead,
                    I18n.T("brio.opt_follow_tip", Playback.SourceName), size: cell, brioTheme: brio))
                    Playback.FollowPlayhead = !Playback.FollowPlayhead;
                ImGui.SameLine(0, 4f * s);
                if(UiWidgets.TogglePill("bc_drive", I18n.T("brio.opt_drive_compact"), Playback.DrivePlayhead,
                    I18n.T("brio.opt_drive_tip", Playback.SourceName), size: cell, brioTheme: brio))
                    Playback.DrivePlayhead = !Playback.DrivePlayhead;

                if(UiWidgets.TogglePill("bc_frz", I18n.T("brio.opt_freeze_compact"), Playback.FreezeWhileScrubbing,
                    I18n.T("brio.opt_freeze_tip"), size: cell, brioTheme: brio))
                    Playback.FreezeWhileScrubbing = !Playback.FreezeWhileScrubbing;
                ImGui.SameLine(0, 4f * s);
                if(UiWidgets.TogglePill("bc_len", I18n.T("brio.opt_len"), Playback.SyncLength,
                    I18n.T("brio.opt_len_tip"), size: cell, brioTheme: brio))
                    Playback.SyncLength = !Playback.SyncLength;
            }
        }
        else
        {
            if(Playback.Source == PlaybackSource.Vivacity)
            {
                if(UiWidgets.TogglePill("b_fps", I18n.T("brio.opt_fps_full"), Playback.SyncFps,
                    I18n.T("brio.opt_fps_tip"), brioTheme: brio))
                {
                    Playback.SyncFps = !Playback.SyncFps;
                    if(!Playback.SyncFps) _session.SetStatus(I18n.T("status.fps_sync_stopped"), false);
                }
                ImGui.SameLine();
            }
            if(UiWidgets.TogglePill("b_follow", I18n.T("brio.opt_follow_full"), Playback.FollowPlayhead,
                I18n.T("brio.opt_follow_tip", Playback.SourceName), brioTheme: brio))
                Playback.FollowPlayhead = !Playback.FollowPlayhead;
            ImGui.SameLine();
            if(UiWidgets.TogglePill("b_drive", I18n.T("brio.opt_drive_full"), Playback.DrivePlayhead,
                I18n.T("brio.opt_drive_tip", Playback.SourceName), brioTheme: brio))
                Playback.DrivePlayhead = !Playback.DrivePlayhead;
            ImGui.SameLine();
            if(UiWidgets.TogglePill("b_len", I18n.T("brio.opt_len"), Playback.SyncLength,
                I18n.T("brio.opt_len_tip"), brioTheme: brio))
                Playback.SyncLength = !Playback.SyncLength;
            if(Playback.Source == PlaybackSource.Animation)
            {
                ImGui.SameLine();
                if(UiWidgets.TogglePill("b_frz", I18n.T("brio.opt_freeze_full"), Playback.FreezeWhileScrubbing,
                    I18n.T("brio.opt_freeze_tip"), brioTheme: brio))
                    Playback.FreezeWhileScrubbing = !Playback.FreezeWhileScrubbing;
            }
        }
    }

    // ---------------- Brio Integration Secondary Page ----------------

    private void DrawBrioTab(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;

        // ---- Card 1: Connection & Sync Source ----
        using(UiWidgets.Card("brio_sync_card", brio))
        {
            UiWidgets.SectionHeader(I18n.T("brio.card_sync_title"), brio, FontAwesomeIcon.Link);
            DrawBrioSyncContent(brio, compact: false);
        }

        if(!_brio.IsConnected) return;
        ImGui.Spacing();

        // ---- Lower Dual Cards: XAT Sync (left) + Bake to Free Cam (right) ----
        float availW = ImGui.GetContentRegionAvail().X;
        bool sideBySide = availW >= 500f * s;
        float colW = sideBySide ? (availW - 8f * s) * 0.5f : availW;
        float childH = MathF.Max(220f * s, ImGui.GetContentRegionAvail().Y);

        if(sideBySide)
        {
            if(ImGui.BeginChild("##brio_xat_col", new Vector2(colW, childH), true, ImGuiWindowFlags.AlwaysUseWindowPadding))
                DrawBrioXatBody(brio);
            ImGui.EndChild();
            ImGui.SameLine(0, 8f * s);
            if(ImGui.BeginChild("##brio_bake_col", new Vector2(0, childH), true, ImGuiWindowFlags.AlwaysUseWindowPadding))
                DrawBrioBakeBody(gpose, brio);
            ImGui.EndChild();
        }
        else
        {
            using(UiWidgets.Card("brio_xat_card", brio)) DrawBrioXatBody(brio);
            ImGui.Spacing();
            using(UiWidgets.Card("brio_bake_card", brio)) DrawBrioBakeBody(gpose, brio);
        }
    }

    private void DrawBrioXatBody(bool brio)
    {
        UiWidgets.SectionHeader(I18n.T("brio.xat_title"), brio, FontAwesomeIcon.Play,
            I18n.T("brio.xat_tip", Playback.SourceName));

        int startFrame = _sync.Bound ? _sync.StartFrame : _tl.FirstFrame;
        ImGui.TextDisabled(Playback.Source == PlaybackSource.Vivacity
            ? I18n.T("brio.xat_start_vivacity", startFrame)
            : I18n.T("brio.xat_start_anim", startFrame, $"{startFrame / (float)_tl.Fps:0.00}"));

        ImGui.Spacing();
        ImGui.BeginDisabled(!_brio.CanSync || _comp == null || !Playback.SourceAvailable);
        if(!_sync.Bound)
        {
            if(UiWidgets.IconTextButton("xat_bind", FontAwesomeIcon.Link, I18n.T("brio.xat_bind"),
                I18n.T("brio.xat_bind_tip", Playback.SourceName), active: true, brioTheme: brio))
                _session.Try(_session.BindXat);
        }
        else if(UiWidgets.DangerButton("xat_unbind", FontAwesomeIcon.Unlink, I18n.T("brio.xat_unbind"), I18n.T("brio.xat_unbind_tip"), brioTheme: brio))
            _session.Try(_session.UnbindXat);
        ImGui.EndDisabled();

        if(_sync.Bound)
        {
            ImGui.Spacing();
            UiWidgets.StatusDot(XcpStyle.Info, _sync.Status);
        }
    }

    private void DrawBrioBakeBody(bool gpose, bool brio)
    {
        float s = XcpStyle.Scale;
        UiWidgets.SectionHeader(I18n.T("brio.bake_title"), brio, FontAwesomeIcon.Fire,
            I18n.T("brio.bake_tip"));

        if(Playback.Source != PlaybackSource.Vivacity)
        {
            ImGui.TextColored(XcpStyle.Warning, I18n.T("brio.bake_vivacity_only"));
            return;
        }

        var cams = _brio.CanBake ? _brio.GetFreeCameras() : [];
        if(cams.Count == 0)
        {
            ImGui.TextColored(XcpStyle.Warning, I18n.T("brio.bake_no_free_cam"));
            return;
        }

        _bakeCamIndex = Math.Clamp(_bakeCamIndex, 0, cams.Count - 1);
        var names = cams.Select(c => c.Name + (c.InTimeline ? "" : I18n.T("brio.bake_not_in_timeline"))).ToArray();
        string camLbl = I18n.T("common.camera");
        ImGui.SetNextItemWidth(MathF.Max(140f * s, UiWidgets.InnerAvailWidth - ImGui.CalcTextSize(camLbl).X - 16f * s));
        ImGui.Combo($"{camLbl}##bake_cam", ref _bakeCamIndex, names, names.Length);

        ImGui.SetNextItemWidth(72f * s);
        ImGui.InputInt($"{I18n.T("brio.bake_step")}##bake_step", ref _bake.StepFrames);
        _bake.StepFrames = Math.Clamp(_bake.StepFrames, 1, 30);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(72f * s);
        float baseDeg = _bake.BaseFov * 180f / MathF.PI;
        if(ImGui.DragFloat($"{I18n.T("brio.bake_base_fov")}##bake_fov", ref baseDeg, 0.1f, 20f, 120f, "%.1f")) _bake.BaseFov = baseDeg * MathF.PI / 180f;
        UiWidgets.Tooltip(I18n.T("brio.bake_base_fov_tip"));

        ImGui.Checkbox($"{I18n.T("brio.bake_clear_existing")}##bake_clr", ref _bake.ClearExisting);

        if(_tl.Fps != _brio.TimelineFps)
            ImGui.TextColored(XcpStyle.Warning, I18n.T("brio.bake_fps_diff", _tl.Fps, _brio.TimelineFps));

        ImGui.Spacing();
        ImGui.BeginDisabled(_comp == null || !gpose);
        if(UiWidgets.IconTextButton("bake_go", FontAwesomeIcon.Fire, I18n.T("brio.bake_btn"),
            I18n.T("brio.bake_btn_tip"), active: true, brioTheme: brio))
            _session.Try(() => _session.BakeToCamera(cams[_bakeCamIndex]));
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(!_bake.CanUndo);
        if(UiWidgets.IconTextButton("bake_undo", FontAwesomeIcon.Reply, I18n.T("brio.bake_undo"), I18n.T("brio.bake_undo_tip"), brioTheme: brio))
            _session.Try(_session.UndoBake);
        ImGui.EndDisabled();

        if(!string.IsNullOrEmpty(_bake.Status))
        {
            ImGui.Spacing();
            UiWidgets.StatusDot(XcpStyle.Info, _bake.Status);
        }
    }
}
