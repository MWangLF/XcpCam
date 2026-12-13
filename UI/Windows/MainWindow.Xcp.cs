using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using XcpCam.Core;
using XcpCam.Application;

namespace XcpCam;

public sealed partial class MainWindow
{
    private static string ImportModalId => $"{I18n.T("xcp.import_modal.title")}###xcpcam_import_modal";

    private bool _embedProject = true;
    private string _lastDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    private bool _brioFrameCount;
    private float _positionTolerance = 0.001f, _angleTolerance = 0.05f, _fovTolerance = 0.01f;
    private int[] _cutCandidates = [];
    private readonly HashSet<int> _importCuts = [];
    private int _cutPage;
    private Task<ImportPreview>? _importWork;
    private CancellationTokenSource? _importCancel;
    private ImportPreview? _importPreview;
    private bool _openImportModal;

    private void OpenImportDialog()
    {
        FileDialog.OpenFileDialog($"{I18n.T("xcp.dialog.import")}###xcpcam_import", "XAT Camera File{.xcp}", (ok, paths) =>
        {
            if(!ok || paths.Count == 0) return;
            var path = paths[0];
            _brioFrameCount = false;
            _cutCandidates = []; _importCuts.Clear(); _cutPage = 0;
            _importPreview = null;
            _openImportModal = true;
            _lastDir = Path.GetDirectoryName(path) ?? _lastDir;
            StartImportWork(token => XcpProjectFiles.Read(path, token));
        }, 1, _lastDir, true);
    }

    private void StartImportWork(Func<CancellationToken, ImportPreview> build)
    {
        _importCancel?.Cancel();
        _importCancel?.Dispose();
        _importCancel = new CancellationTokenSource();
        var token = _importCancel.Token;
        _importWork = Task.Run(() => build(token), token);
    }

    /// <summary>File dropdown entries shown inside the top header's [File▾] popup.</summary>
    private void DrawFileMenuItems()
    {
        if(ImGui.MenuItem(I18n.T("xcp.menu.import"))) OpenImportDialog();
        UiWidgets.Tooltip(I18n.T("xcp.menu.import_tip"));

        bool canExport = _comp != null;
        if(ImGui.MenuItem(I18n.T("xcp.menu.export"), "", false, canExport)) OpenSaveDialog();
        if(canExport && _comp!.CutFrames.Count > 0)
            UiWidgets.Tooltip(I18n.T("xcp.menu.export_cut_tip"));
        else if(!canExport)
            UiWidgets.Tooltip(I18n.T("xcp.menu.export_disabled_tip"));

        if(ImGui.MenuItem(I18n.T("render.title"), "", false, canExport)) OpenRenderSettings();
        ImGui.Separator();
        if(ImGui.MenuItem(I18n.T("xcp.menu.embed_project"), "", _embedProject)) _embedProject = !_embedProject;
        UiWidgets.Tooltip(I18n.T("xcp.menu.embed_project_tip"));

        if(_importPreview != null || _importWork != null)
        {
            ImGui.Separator();
            if(ImGui.MenuItem(I18n.T("xcp.menu.open_preview"))) _openImportModal = true;
        }
    }

    /// <summary>Polls background import work and renders the standalone Brio-styled import preview modal.</summary>
    private void DrawImportModal(bool brioTheme)
    {
        if(_importWork is { IsCompleted: true } work)
        {
            try
            {
                var result = work.GetAwaiter().GetResult();
                if(_importCancel?.IsCancellationRequested != true)
                {
                    _importPreview = result;
                    _openImportModal = true;
                    if(!result.HasProject && result.Timeline == null && result.Frames.Count <= XcpMotionImport.MaxFrames + 1)
                        _cutCandidates = XcpProjectFiles.FindCutCandidates(result.Frames);
                }
            }
            catch(OperationCanceledException) { }
            catch(Exception ex) { _session.SetStatus(I18n.T("xcp.import.failed", ex.Message), true); _openImportModal = false; }
            _importWork = null;
            _importCancel?.Dispose(); _importCancel = null;
        }

        string modalId = ImportModalId;
        if(_openImportModal && (_importWork != null || _importPreview != null))
        {
            ImGui.OpenPopup(modalId);
            _openImportModal = false;
        }

        float s = XcpStyle.Scale;
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(460f * s, 0), new Vector2(640f * s, 680f * s));

        bool modalOpen = true;
        if(!ImGui.BeginPopupModal(modalId, ref modalOpen, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        if(!modalOpen)
        {
            _importCancel?.Cancel();
            _importPreview = null;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        if(_importWork != null)
        {
            UiWidgets.StatusDot(XcpStyle.Info, I18n.T("xcp.import.parsing"));
            ImGui.Spacing();
            if(UiWidgets.IconTextButton("cancel_imp", FontAwesomeIcon.Times, I18n.T("xcp.import.cancel"), brioTheme: brioTheme))
            {
                _importCancel?.Cancel();
                _importPreview = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
            return;
        }

        if(_importPreview is not { } preview)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        UiWidgets.SectionHeader(Path.GetFileName(preview.Path), brioTheme, FontAwesomeIcon.FileImport);
        if(!string.IsNullOrEmpty(preview.Warning))
        {
            ImGui.TextColored(XcpStyle.Warning, preview.Warning);
            ImGui.Spacing();
        }

        if(!preview.HasProject)
        {
            using(UiWidgets.Card("imp_fit_card", brioTheme))
            {
                if(!preview.PaddingRemoved && ImGui.Checkbox($"{I18n.T("xcp.import.match_brio_len")}##brio_len", ref _brioFrameCount))
                    _importPreview = preview = preview with { Timeline = null, Details = "" };
                int count = preview.Frames.Count - (_brioFrameCount ? 1 : 0);
                ImGui.TextDisabled(I18n.T("xcp.import.samples_info", count, $"{Math.Max(count - 1, 0) / 30.0:0.###}"));

                bool hasBase = CameraCapture.TryGetBase(_targets, out var pos, out var rot, out var name, out var error);
                if(hasBase)
                    UiWidgets.StatusDot(XcpStyle.Success, I18n.T("xcp.import.base_ok", name, $"{pos.X:0.##}", $"{pos.Y:0.##}", $"{pos.Z:0.##}"));
                else
                    UiWidgets.StatusDot(XcpStyle.Warning, error);

                ImGui.Spacing();
                if(DrawFitOptions(count)) _importPreview = preview = preview with { Timeline = null, Details = "" };
                if(count > XcpMotionImport.MaxFrames)
                    ImGui.TextColored(XcpStyle.Danger, I18n.T("xcp.import.too_many_frames", XcpMotionImport.MaxFrames));

                ImGui.Spacing();
                ImGui.BeginDisabled(!hasBase || count <= 0 || count > XcpMotionImport.MaxFrames);
                if(UiWidgets.IconTextButton("fit_btn", FontAwesomeIcon.Magic, I18n.T("xcp.import.fit_btn"),
                    I18n.T("xcp.import.fit_btn_tip"), active: preview.Timeline == null, brioTheme: brioTheme))
                {
                    _importPreview = preview = preview with { Timeline = null, Details = "" };
                    var cuts = _importCuts.Where(frame => frame < count).ToHashSet();
                    var tolerance = (_positionTolerance, _angleTolerance, _fovTolerance);
                    StartImportWork(token => XcpProjectFiles.Fit(preview, count, pos, rot, name, tolerance, cuts, token));
                }
                ImGui.EndDisabled();
            }
            ImGui.Spacing();
        }

        if(preview.Timeline != null)
        {
            using(UiWidgets.Card("imp_ready_card", brioTheme))
            {
                UiWidgets.StatusDot(XcpStyle.Success, I18n.T("xcp.import.ready"));
                ImGui.TextWrapped(preview.Details);
                if(preview.HasProject)
                    ImGui.TextDisabled(I18n.T("xcp.import.world_note"));
            }
            ImGui.Spacing();
        }

        ImGui.Separator();
        ImGui.Spacing();
        if(preview.Timeline != null)
        {
            ImGui.BeginDisabled(_session.Recorder.IsRecording);
            if(UiWidgets.IconTextButton("apply_imp", FontAwesomeIcon.Check, I18n.T("xcp.import.apply_btn"),
                I18n.T("xcp.import.apply_btn_tip"), active: true, brioTheme: brioTheme))
            {
                _session.Try(() => ApplyImport(preview));
                if(_importPreview == null) ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
        }
        if(UiWidgets.IconTextButton("close_imp", FontAwesomeIcon.Times, I18n.T("common.close"), brioTheme: brioTheme))
        {
            _importPreview = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private bool DrawFitOptions(int count)
    {
        if(!ImGui.TreeNode($"{I18n.T("xcp.fit.options")}###xcp_fit_opts")) return false;
        float w = 130f * XcpStyle.Scale;
        ImGui.SetNextItemWidth(w);
        bool changed = ImGui.DragFloat($"{I18n.T("xcp.fit.pos_tol")}##pos_tol", ref _positionTolerance, 0.0001f, 0.00001f, 1f, "%.5f");
        ImGui.SetNextItemWidth(w);
        changed |= ImGui.DragFloat($"{I18n.T("xcp.fit.angle_tol")}##ang_tol", ref _angleTolerance, 0.005f, 0.001f, 10f, "%.3f");
        ImGui.SetNextItemWidth(w);
        changed |= ImGui.DragFloat($"{I18n.T("xcp.fit.fov_tol")}##fov_tol", ref _fovTolerance, 0.001f, 0.001f, 10f, "%.3f");
        if(_cutCandidates.Length > 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled(I18n.T("xcp.fit.cuts_hint"));
            const int pageSize = 8;
            if(_cutPage > 0 && ImGui.SmallButton($"{I18n.T("xcp.fit.prev_page")}##cut_prev")) _cutPage--;
            if(_cutPage > 0 && (_cutPage + 1) * pageSize < _cutCandidates.Length) ImGui.SameLine();
            if((_cutPage + 1) * pageSize < _cutCandidates.Length && ImGui.SmallButton($"{I18n.T("xcp.fit.next_page")}##cut_next")) _cutPage++;
            foreach(int frame in _cutCandidates.Skip(_cutPage * pageSize).Take(pageSize).Where(f => f < count))
            {
                bool cut = _importCuts.Contains(frame);
                if(!ImGui.Checkbox($"{I18n.T("xcp.fit.cut_frame", frame)}##cut_{frame}", ref cut)) continue;
                if(cut) _importCuts.Add(frame); else _importCuts.Remove(frame);
                changed = true;
            }
        }
        ImGui.TreePop();
        return changed;
    }

    private void ApplyImport(ImportPreview preview)
    {
        _session.Files.Apply(preview);
        _curveTool.ClearSelection(); _curveTool.CurveId = null; _curveTool.PointTrack = null;
        _graphShot = 0; _graphNode = Guid.Empty;
        _tlw.FitAll(_tl, MathF.Max(500f, ImGui.GetWindowWidth() - (_config.SidebarOpen ? _config.SidebarWidth : 0f)));
        _importPreview = null;
    }

    private void OpenSaveDialog()
    {
        FileDialog.SaveFileDialog($"{I18n.T("xcp.dialog.export")}###xcpcam_save", "XAT Camera File{.xcp}", "camera", ".xcp",
            (ok, path) =>
            {
                if(!ok) return;
                if(!path.EndsWith(".xcp", StringComparison.OrdinalIgnoreCase)) path += ".xcp";
                if(_session.Files.Export(path, _embedProject)) _lastDir = Path.GetDirectoryName(path) ?? _lastDir;
            }, _lastDir, true);
    }
}
