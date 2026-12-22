using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Models;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Numerics;

namespace MareSynchronos.UI;

internal class PairAnalysisViewerUI : WindowMediatorSubscriberBase
{
    private readonly UiSharedService _uiSharedService;
    private readonly PairManager _pairManager;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfig;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtilService;
    private RefreshMode _refreshMode = RefreshMode.Live;
    private DateTime _lastUpdate = DateTime.MinValue;
    private ImmutableList<Pair> _cachedVisiblePairs = ImmutableList<Pair>.Empty;
    private bool _manualRefresh = false;
    private readonly HashSet<string> _pauseClicked = new();
    private readonly Dictionary<string, UserPermissions> _edited = new(StringComparer.Ordinal);
    public float idmaxl = ImGui.CalcTextSize("WWWWWWWWWWWW").X; //calculate width of 11 W's, UID are only 10 and w are usually max width as far as the glyphs advance is concerned, so using it as a width anchor, is fine. so this provides ample padding but still consistent. The number of W's can be adjusted to your liking but 11 suffices visually.
    private readonly UiTheme _theme;
    private Pair? _lastSoftTarget = null;
    private bool _softTargetOnRowSelect = false;
    private string _pausedPairFilter = string.Empty;
    private string _filteredPairFilter = string.Empty;
    private bool _pinuserprofiles = false;

    private static readonly (AppearanceFilterReason Reason, string Name)[] FilteringFeatures =
    [
        (AppearanceFilterReason.None, "All features"),
        (AppearanceFilterReason.Ipc, "IPC filter"),
        (AppearanceFilterReason.Temporary, "Temporary filter"),
        (AppearanceFilterReason.Threshold, "Auto Threshold Pausing"),
        (AppearanceFilterReason.ModFiltering, "Mod Filtering")
    ];

    public PairAnalysisViewerUI(ILogger<PairAnalysisViewerUI> logger, MareMediator mediator, PerformanceCollectorService performanceCollector,
        UiSharedService uiSharedService, PairManager pairManager, PlayerPerformanceConfigService playerPerformanceConfigService, ServerConfigurationManager serverConfigurationManager,
        ApiController apiController, DalamudUtilService dalamudUtilService, UiTheme theme) : base(logger, mediator, "Pair Analysis Viewer", performanceCollector)
    {
        _uiSharedService = uiSharedService;
        _pairManager = pairManager;
        _playerPerformanceConfig = playerPerformanceConfigService;
        _serverConfigurationManager = serverConfigurationManager;
        _apiController = apiController;
        _dalamudUtilService = dalamudUtilService;
        _theme = theme;
        SizeConstraints = new()
        {
            MinimumSize = new(1100, 500),
            MaximumSize = new(1100, 2000)
        };
    }

    private enum RefreshMode
    {
        Live,
        Sec5,
        Sec30,
        Manual,
    }

    private enum SortByID
    {
        None,
        UID,
        Name,
        FileSize,
        VRAM,
        Triangles,
        Sound,
        VFX
    }

    private SortByID sortBy = SortByID.None;
    private bool sortAscending = true;

    public static void CenterItemInColumn(Action drawAction)
    {
        float cellWidth = ImGui.GetColumnWidth();
        Vector2 itemSize = ImGui.CalcTextSize("A");
        float cursorX = ImGui.GetCursorPosX();
        ImGui.SetCursorPosX(cursorX + (cellWidth - itemSize.X) / 2);

        drawAction.Invoke();
    }

    private bool defaultSortApplied = false;

    private static bool PermissionsEqual(UserPermissions a, UserPermissions b) => a == b;

    private static ImmutableList<Pair> ImmutablePairList(IEnumerable<KeyValuePair<Pair, List<GroupFullInfoDto>>> u) => u.Select(k => k.Key).ToImmutableList();

    private enum AnalysisTabs
    {
        Visible,
        Filtered,
        Paused,
        Permissions
    }

    private UiNav.Tab<AnalysisTabs>? _selectedTabAnalysis;

    private IReadOnlyList<UiNav.Tab<AnalysisTabs>>? _analysisTabs;
    private IReadOnlyList<UiNav.Tab<AnalysisTabs>> AnalysisTabsList => _analysisTabs ??=
    [
        new(AnalysisTabs.Visible, "Visible Players", DrawVisible, FontAwesomeIcon.Eye),
        new(AnalysisTabs.Filtered, "Filtered Pairs", () => DrawPairTable(filtered: true), FontAwesomeIcon.Filter),
        new(AnalysisTabs.Paused, "Paused Pairs", () => DrawPairTable(filtered: false), FontAwesomeIcon.Pause),
        new(AnalysisTabs.Permissions, "Permissions", DrawPermissions, FontAwesomeIcon.Key),
    ];

    protected override void DrawInternal()
    {
        using var windowStyle = _theme.PushWindowStyle();

        _selectedTabAnalysis = UiNav.DrawTabsUnderline(_theme, AnalysisTabsList, _selectedTabAnalysis, iconFont: _uiSharedService.IconFont);

        DrawFPS();

        //Ui.DrawHorizontalRule(_theme);
        ImGuiHelpers.ScaledDummy(2f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(2f);

        _selectedTabAnalysis.TabAction.Invoke();
    }

    private void DrawVisible()
    {
        using var imGuiId = ImRaii.PushId("visible");
        var shouldUpdate = false;
        var now = DateTime.UtcNow;

        switch (_refreshMode)
        {
            case RefreshMode.Live:
                _lastUpdate = now;
                shouldUpdate = true;
                break;
            case RefreshMode.Sec5:
                if ((now - _lastUpdate).TotalSeconds > 5)
                {
                    _lastUpdate = now;
                    shouldUpdate = true;
                }
                break;
            case RefreshMode.Sec30:
                if ((now - _lastUpdate).TotalSeconds > 30)
                {
                    _lastUpdate = now;
                    shouldUpdate = true;
                }
                break;
            case RefreshMode.Manual:
                break;
            default:
                break;
        }

        var headerStart = ImGui.GetCursorPos();
        ImGui.SetCursorPosY(headerStart.Y - 8f * ImGuiHelpers.GlobalScale);
        _uiSharedService.BigText($"Visible Players ({_cachedVisiblePairs.Count})");
        ImGui.SameLine();
        ImGui.SetCursorPosY(headerStart.Y);
        ImGui.Checkbox("Enable SoftTarget On Row Selection", ref _softTargetOnRowSelect);
        ImGui.SameLine();
        ImGui.SetCursorPosY(headerStart.Y);
        ImGui.Checkbox("Pin Users With Profiles", ref _pinuserprofiles);

        var style = ImGui.GetStyle();
        float comboW = 150f * ImGuiHelpers.GlobalScale;
        float updateW = ImGui.CalcTextSize("Update").X + style.FramePadding.X * 2f;
        float controlsW = comboW + style.ItemSpacing.X + updateW;
        float contentMinX = ImGui.GetWindowContentRegionMin().X;
        float contentMaxX = ImGui.GetWindowContentRegionMax().X;
        float controlsX = MathF.Max(contentMinX, contentMaxX - controlsW);

        ImGui.SameLine(controlsX);
        ImGui.SetCursorPosY(headerStart.Y);
        ImGui.SetNextItemWidth(comboW);
        _uiSharedService.DrawCombo("###refreshInterval", [RefreshMode.Live, RefreshMode.Sec5, RefreshMode.Sec30, RefreshMode.Manual],
            (s) => s switch
            {
                RefreshMode.Live => "Live",
                RefreshMode.Sec5 => "Refresh 5s",
                RefreshMode.Sec30 => "Refresh 30s",
                RefreshMode.Manual => "Manual",
                _ => throw new NotSupportedException()
            }, (s) =>
            {
                switch (s)
                {
                    case RefreshMode.Live:
                        _refreshMode = RefreshMode.Live; break;
                    case RefreshMode.Sec5:
                        _refreshMode = RefreshMode.Sec5; break;
                    case RefreshMode.Sec30:
                        _refreshMode = RefreshMode.Sec30; break;
                    case RefreshMode.Manual:
                        _refreshMode = RefreshMode.Manual; break;
                }
            }, RefreshMode.Live);
        ImGui.SameLine();
        ImGui.SetCursorPosY(headerStart.Y);
        if (ImGui.Button("Update"))
        {
            _manualRefresh = true;
        }

        ImGuiHelpers.ScaledDummy(2f);
        ImGui.Separator();

        if (shouldUpdate || _manualRefresh)
        {
            _manualRefresh = false;
            var allPairs = _pairManager.PairsWithGroups.ToDictionary(k => k.Key, k => k.Value);
            bool FilterVisibleUsers(KeyValuePair<Pair, List<GroupFullInfoDto>> u) => u.Key.IsVisible;
            _cachedVisiblePairs = ImmutablePairList(allPairs.Where(FilterVisibleUsers));
        }
        var allVisiblePairs = _cachedVisiblePairs;

        var cursorPos = ImGui.GetCursorPosY();
        var max = ImGui.GetWindowContentRegionMax();
        var min = ImGui.GetWindowContentRegionMin();
        var width = max.X - min.X;
        var height = max.Y - cursorPos;
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, UiScale.ScaledVector(4f, 4f));

        if (ImGui.BeginTable("AnalysisTable", 9,
                ImGuiTableFlags.ScrollY |
                ImGuiTableFlags.RowBg |
                ImGuiTableFlags.SortMulti,
                new Vector2(width, height)))
        {
            try
            {
                ImGui.TableSetupScrollFreeze(0, 1);

                // Use the widest header or value for all five columns.
                float metricWidth = ImGui.CalcTextSize("File Size\nVRAM\nTriangles\nVFX\nSound").X;
                var metrics = new Dictionary<Pair, (string FileSize, string Vram, string Triangles)>(allVisiblePairs.Count);
                foreach (var pair in allVisiblePairs)
                {
                    var fileSize = pair.LastAppliedDataBytes >= 0 ? UiSharedService.ByteToString(pair.LastAppliedDataBytes) : "--";
                    var vram = pair.LastAppliedApproximateVRAMBytes >= 0 ? UiSharedService.ByteToString(pair.LastAppliedApproximateVRAMBytes) : "--";
                    var tris = pair.LastAppliedDataTris;
                    var triangles = tris >= 1000 ? (tris / 1000d).ToString("0.0'k'") : tris > 0 ? tris.ToString() : "--";
                    metrics[pair] = (fileSize, vram, triangles);
                    metricWidth = MathF.Max(metricWidth, ImGui.CalcTextSize(fileSize).X);
                    metricWidth = MathF.Max(metricWidth, ImGui.CalcTextSize(vram).X);
                    metricWidth = MathF.Max(metricWidth, ImGui.CalcTextSize(triangles).X);
                }

                var vfxIconWidth = _uiSharedService.GetIconSize(FontAwesomeIcon.WandMagicSparkles).X;
                var soundIconWidth = _uiSharedService.GetIconSize(FontAwesomeIcon.VolumeOff).X;
                ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, 24f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthStretch, 1f);
                ImGui.TableSetupColumn("Alias", ImGuiTableColumnFlags.WidthStretch, 1.5f);
                ImGui.TableSetupColumn("File Size", ImGuiTableColumnFlags.WidthFixed, metricWidth);
                ImGui.TableSetupColumn("VRAM", ImGuiTableColumnFlags.WidthFixed, metricWidth);
                ImGui.TableSetupColumn("Triangles", ImGuiTableColumnFlags.WidthFixed, metricWidth);
                ImGui.TableSetupColumn("VFX", ImGuiTableColumnFlags.WidthFixed, metricWidth);
                ImGui.TableSetupColumn("Sound", ImGuiTableColumnFlags.WidthFixed, metricWidth);
                float filterWidth = MathF.Max(ImGuiHelpers.GetButtonSize("Filter").X, ImGuiHelpers.GetButtonSize("Load").X);
                float actionsWidth = filterWidth + ImGuiHelpers.GetButtonSize("Pause").X + ImGuiHelpers.GetButtonSize("Block").X
                    + ImGuiHelpers.GetButtonSize("Refresh").X + style.ItemSpacing.X * 3f;
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, actionsWidth);

                // draw manual heeders clickable for sort
                ImGui.TableNextRow();

                void HeaderCell(string label, int colIndex, SortByID sortKey, bool totheleft = false)
                {
                    // Column Sort
                    if (colIndex >= 1 && colIndex <= 7)
                    {
                        ImGui.TableSetColumnIndex(colIndex);

                    Vector2 cellStart = ImGui.GetCursorPos();
                    float cellWidth = ImGui.GetColumnWidth();
                    Vector2 textSize = ImGui.CalcTextSize(label);

                    if (ImGui.InvisibleButton(label + "Btn", new Vector2(cellWidth, ImGui.GetTextLineHeight())))
                        {
                            if (sortBy == sortKey)
                                sortAscending = !sortAscending;
                            else
                            {
                                sortBy = sortKey;
                                sortAscending = true;
                            }
                        }

                    float indent = totheleft ? 0.0f : (cellWidth - textSize.X) * 0.5f;
                    ImGui.SetCursorPos(new Vector2(cellStart.X + indent, cellStart.Y));

                    ImGui.TextUnformatted(label);

                    ImGui.SetCursorPosY(cellStart.Y + ImGui.GetTextLineHeight());
                    }
                    else
                    {
                        // If outside of the valid range, just render the header cell without sorting logic
                        ImGui.TableSetColumnIndex(colIndex);
                        ImGui.TextUnformatted(label);
                    }
                }

                HeaderCell("", 0, SortByID.None);
                HeaderCell("UID", 1, SortByID.UID, true);
                HeaderCell("Name", 2, SortByID.Name, true);
                HeaderCell("File Size", 3, SortByID.FileSize);
                HeaderCell("VRAM", 4, SortByID.VRAM);
                HeaderCell("Triangles", 5, SortByID.Triangles);
                HeaderCell("VFX", 6, SortByID.VFX);
                HeaderCell("Sound", 7, SortByID.Sound);
                HeaderCell("Actions", 8, SortByID.None, true);

                // Sort my table
                var sortedPairs = allVisiblePairs.ToList();

                if (!defaultSortApplied)
                {
                    sortBy = SortByID.VRAM;
                    sortAscending = false; // false = decending / big to small 
                    defaultSortApplied = true;
                }

                if (sortBy != SortByID.None || _pinuserprofiles)
                {
                    sortedPairs.Sort((a, b) =>
                    {
                        if (_pinuserprofiles)
                        {
                            int profilecompare = b.HasProfile.CompareTo(a.HasProfile);//flipping this to (a.HasProfile.CompareTo(b.HasProfile) will pin to the bottom
                            if (profilecompare != 0)
                            {
                                return profilecompare;
                            }
                        }
                        int cmp = sortBy switch
                        {
                            SortByID.VFX => Nullable.Compare(a.LastLoadedVFXSinceRedrawTime, b.LastLoadedVFXSinceRedrawTime),
                            SortByID.Sound => Nullable.Compare(a.LastLoadedSoundSinceRedrawTime, b.LastLoadedSoundSinceRedrawTime),
                            SortByID.UID => string.Compare(a.UserData.UID, b.UserData.UID, StringComparison.OrdinalIgnoreCase),
                            SortByID.Name => string.Compare(a.PlayerName ?? "", b.PlayerName ?? "", StringComparison.OrdinalIgnoreCase),
                            SortByID.FileSize => a.LastAppliedDataBytes.CompareTo(b.LastAppliedDataBytes),
                            SortByID.VRAM => a.LastAppliedApproximateVRAMBytes.CompareTo(b.LastAppliedApproximateVRAMBytes),
                            SortByID.Triangles => a.LastAppliedDataTris.CompareTo(b.LastAppliedDataTris),
                            _ => 0
                        };
                        return sortAscending ? cmp : -cmp;
                    });
                }

                Pair? softTarget = null;

                // time to draw table data.
                foreach (var pair in sortedPairs)
                {
                    ImGui.PushID(pair.UserData.UID);

                    var filterReasons = pair.AppearanceFilterReasons;
                    var (usePairColor, pairColor) = _uiSharedService.GetPairNameColorForUiList(pair, filterReasons);

                    float rowStartHeightStart = ImGui.GetCursorPosY();

                    ImGui.TableNextRow();

                    // Visible Eyeball Icon
                    ImGui.TableSetColumnIndex(0);
                    ImGui.AlignTextToFramePadding();
                    float cellWidth = ImGui.GetColumnWidth();
                    Vector2 iconSize = ImGui.CalcTextSize(FontAwesomeIcon.Eye.ToIconString()); // approximate width of icon
                    float indent = (cellWidth - iconSize.X) * 0.5f;
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + indent);
                    _uiSharedService.IconText(FontAwesomeIcon.Eye, ImGuiColors.ParsedGreen);
                    UiSharedService.AttachToolTip("Target " + pair.PlayerName);
                    if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    if (ImGui.IsItemClicked()) Mediator.Publish(new TargetPairMessage(pair, TargetType.Target));

                    // UID Column                     
                    ImGui.TableSetColumnIndex(1);
                    ImGui.AlignTextToFramePadding();
                    using var targetColor = ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor);
                    TableHelper.CText(pair.UserData.UID, centerHorizontally: false, leftPadding: 0f);
                    targetColor.Dispose();
                    UiSharedService.CopyUidOnClick(pair.UserData.UID);
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Middle))
                    {
                        Mediator.Publish(new ProfileOpenStandaloneMessage(pair));
                    }
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons, "Left click to copy UID" + UiSharedService.TooltipSeparator + "Middle mouse button to open user profile");

                    if (!(!pair.HasProfile || pair.IsPaused || pair.UserPair.OtherPermissions.IsPaused() || pair.IsOneSidedPair))
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(idmaxl);
                        //ImGui.AlignTextToFramePadding();

                        _uiSharedService.IconText(FontAwesomeIcon.Portrait);

                        UiSharedService.AttachToolTip("Open Profile");

                        if (ImGui.IsItemHovered())
                            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

                        if (ImGui.IsItemClicked())
                            Mediator.Publish(new ProfileOpenStandaloneMessage(pair));
                    }                    

                    // Name Column
                    ImGui.TableSetColumnIndex(2);
                    ImGui.AlignTextToFramePadding();
                    using var aliasColor = ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor);
                    TableHelper.CText(pair.PlayerName ?? "", centerHorizontally: false, leftPadding: 0f);
                    aliasColor.Dispose();
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons);

                    var (fileSize, vram, triangles) = metrics[pair];

                    ImGui.TableSetColumnIndex(3);
                    DrawMetric(fileSize);
                    if (pair.LastAppliedDataBytes >= 0 && ImGui.IsItemHovered())
                    {
                        var redirects = pair.LastAppliedCompressedAlternates >= 0 ? pair.LastAppliedCompressedAlternates.ToString() : "--";
                        UiSharedService.AttachToolTip($"Compression redirects: {redirects} (Go to Settings > Performance to manage automatic compression)");
                    }

                    ImGui.TableSetColumnIndex(4);
                    var vramOver = pair.LastAppliedApproximateVRAMBytes - _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024L * 1024L;
                    DrawMetric(pair.LastAppliedDataBytes >= 0 ? vram : "--", vramOver > 0);
                    if (pair.LastAppliedDataBytes >= 0 && vramOver > 0 && ImGui.IsItemHovered())
                    {
                        UiSharedService.AttachToolTip($"Exceeds your threshold by {UiSharedService.ByteToString(vramOver)}.");
                    }

                    ImGui.TableSetColumnIndex(5);
                    var trisOver = pair.LastAppliedDataTris - _playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000L;
                    DrawMetric(triangles, trisOver > 0);
                    if (trisOver > 0 && ImGui.IsItemHovered())
                    {
                        UiSharedService.AttachToolTip($"Exceeds your threshold by {trisOver:N0} triangles.");
                    }

                    // VFX Column Goes Here
                    ImGui.TableSetColumnIndex(6);
                    ImGui.AlignTextToFramePadding();
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (ImGui.GetColumnWidth() - vfxIconWidth) * 0.5f);

                    if (pair.LastLoadedVFXSinceRedrawTime != null)
                    {
                        var timepassed2 = DateTimeOffset.UtcNow - pair.LastLoadedVFXSinceRedrawTime.Value;

                        FontAwesomeIcon icon = FontAwesomeIcon.WandMagicSparkles;

                        var color2 = UiSharedService.TimePassedIconColor(timepassed2, ImGuiColors.ParsedPink);
                        if (timepassed2.TotalMinutes <= TableHelper.decaylimit)
                        {


                            _uiSharedService.IconText(icon, color2);

                            UiSharedService.AttachToolTip(
                                $"Started playing modded VFX {UiSharedService.ApproxElapsedTimeToString(timepassed2)}." +
                                $"{UiSharedService.TooltipSeparator}CTRL + Click to disable VFX sync with {pair.UserData.AliasOrUID}."
                            );

                            if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
                            {
                                var perm = pair.UserPair!.OwnPermissions;

                                perm.SetSticky(true);
                                perm.SetDisableVFX(true);
                                _ = _apiController.UserSetPairPermissions(new(pair.UserData, perm));
                            }
                        }
                    }

                    // Sound Column Goes Here
                    ImGui.TableSetColumnIndex(7);
                    ImGui.AlignTextToFramePadding();
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (ImGui.GetColumnWidth() - soundIconWidth) * 0.5f);

                    if (pair.LastLoadedSoundSinceRedrawTime != null)
                    {
                        var timepassed = DateTimeOffset.UtcNow - pair.LastLoadedSoundSinceRedrawTime.Value;

                        FontAwesomeIcon icon = FontAwesomeIcon.VolumeOff;

                        //var color = UiSharedService.TimePassedIconColor(timepassed, ImGuiColors.HealerGreen);
                        var color = UiSharedService.TimePassedIconColor(timepassed, ImGuiColors.HealerGreen);
                        if (timepassed.TotalMinutes <= TableHelper.decaylimit)
                        {


                            _uiSharedService.IconText(icon, color);

                            UiSharedService.AttachToolTip(
                                $"Started playing modded audio {UiSharedService.ApproxElapsedTimeToString(timepassed)}." +
                                $"{UiSharedService.TooltipSeparator}CTRL + Click to disable sound sync with {pair.UserData.AliasOrUID}."
                            );

                            if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
                            {
                                var perm = pair.UserPair!.OwnPermissions;

                                perm.SetSticky(true);
                                perm.SetDisableSounds(true);
                                _ = _apiController.UserSetPairPermissions(new(pair.UserData, perm));
                            }
                        }
                    }

                    // Button options Column
                    ImGui.TableSetColumnIndex(8);
                    ImGui.AlignTextToFramePadding();
                    if (filterReasons != AppearanceFilterReason.None)
                    {
                        using (ImRaii.Disabled(!pair.CanForceLoadAppearance || !UiSharedService.CtrlPressed()))
                        {
                            if (ImGui.Button("Load", new Vector2(filterWidth, 0)))
                            {
                                pair.ForceLoadAppearance(addOverrides: false);
                            }
                        }
                        UiSharedService.AttachToolTip("Hold CTRL and click to unfilter this pair.");
                    }
                    else
                    {
                        using (ImRaii.Disabled(!pair.CanFilterAppearance))
                        {
                            if (ImGui.Button("Filter", new Vector2(filterWidth, 0)))
                            {
                                pair.FilterAppearance();
                            }
                        }
                        UiSharedService.AttachToolTip("Filter this pair's appearance until you load them or they go offline.");
                    }

                    ImGui.SameLine();
                    if (ImGui.Button("Pause"))
                    {
                        ImGui.OpenPopup("PausePopup");
                    }
                    if (ImGui.BeginPopup("PausePopup"))
                    {
                        var buttonHovered = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonHovered));
                        var buttonActive = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonActive));

                        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, buttonHovered);
                        ImGui.PushStyleColor(ImGuiCol.HeaderActive, buttonActive);
                        try
                        {
                            ImGui.TextUnformatted($"Pair {pair.UserData.AliasOrUID}");
                            UiSharedService.CopyUidOnClick(pair.UserData.UID);
                            ImGui.Separator();
                            if (ImGui.Selectable("Pause"))
                            {
                                Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.Indefinitely));
                            }
                            if (ImGui.Selectable("Pause for 30 minutes"))
                            {
                                Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.ThirtyMinutes));
                            }

                            if (ImGui.Selectable("Pause for 4 hours"))
                            {
                                Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.FourHours));
                            }

                            if (ImGui.Selectable("Pause for 8 hours"))
                            {
                                Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.EightHours));
                            }

                            using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                            {
                                if (ImGui.Selectable("Keep paused (set sticky)"))
                                {
                                    Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Permanent, PauseDuration.Indefinitely));
                                }
                            }
                            UiSharedService.AttachToolTip("Hold CTRL and click to keep this user paused even when a shared syncshell is unpaused.");
                        }
                        finally
                        {
                            ImGui.PopStyleColor(2);
                            ImGui.EndPopup();
                        }
                    }

                    ImGui.SameLine();
                    if (ImGui.Button("Block"))
                    {
                        Mediator.Publish(new OpenBlockUserPopupMessage(pair.UserData));
                    }

                    ImGui.SameLine();
                    if (ImGui.Button("Refresh"))
                    {
                        _ = _apiController.CyclePauseAsync(pair.UserData);
                    }

                    
                    if (TableHelper.SRowhovered(rowStartHeightStart, ImGui.GetCursorPosY()))
                    {
                        //uint color = ImGui.ColorConvertFloat4ToU32(new Vector4(0.4f, 0.6f, 1.0f, 0.5f));
                        var color = ImGui.GetColorU32(ImGuiCol.HeaderHovered);
                        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, color);
                        softTarget = pair;
                    }

                    ImGui.PopID();
                }

                if (_softTargetOnRowSelect)
                {
                    if ((_lastSoftTarget == null && softTarget != null) || (_lastSoftTarget?.PlayerName != softTarget?.PlayerName))
                    {
                        _lastSoftTarget = softTarget;
                        Mediator.Publish(new TargetPairMessage(softTarget, TargetType.SoftTarget));
                        _logger.LogTrace("PAV SoftTarget: {name}", softTarget?.PlayerName ?? "None");
                    }
                }
            }
            finally
            {
                ImGui.EndTable();
            }
        }
    }

    private void DrawPairTable(bool filtered)
    {
        using var id = ImRaii.PushId(filtered ? "filteredPairs" : "pausedPairs");
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - UiScale.ScaledFloat(8f));
        _uiSharedService.BigText(filtered ? "Filtered Pairs" : "Paused Pairs");
        ImGuiHelpers.ScaledDummy(2f);
        ImGui.Separator();

        string? selectedReason = null;
        var selectedFeature = AppearanceFilterReason.None;
        if (filtered)
        {
            UiSharedService.TextWrapped("This shows pairs whose appearance is currently filtered.");
            UiSharedService.TextWrapped("Load restores their appearance without adding overrides. Automatic filters can apply again.");
            ImGuiHelpers.ScaledDummy(2f);
            selectedFeature = _uiSharedService.DrawPairFilters("pairAnalysisFilteredFeature", ref _filteredPairFilter, FilteringFeatures, static feature => feature.Name).Reason;
        }
        else
        {
            UiSharedService.TextWrapped("This shows all pairs you have paused, not just players around you.");
            UiSharedService.TextWrapped("Players may be paused manually, or automatically from exceeding performance thresholds.");
            ImGuiHelpers.ScaledDummy(2f);
            selectedReason = _uiSharedService.DrawPausedPairFilters("pairAnalysisPausedReasonFilter", ref _pausedPairFilter);
        }
        ImGuiHelpers.ScaledDummy(2f);

        var available = ImGui.GetContentRegionAvail();
        var tableWidth = MathF.Max(1f, available.X - UiScale.ScaledFloat(8f));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, UiScale.ScaledVector(8f, 4f));
        using var table = ImRaii.Table("pairTable", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg, new Vector2(tableWidth, available.Y));
        if (!table)
        {
            return;
        }

        var action = filtered ? "Load" : "Unpause";
        var actionsWidth = MathF.Max(ImGuiHelpers.GetButtonSize(action).X, ImGui.CalcTextSize("Actions").X);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("WWWWWWWWWW").X);
        ImGui.TableSetupColumn(filtered ? "Name" : "Alias", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn(filtered ? "Filtering Feature" : "Reason", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, actionsWidth);
        ImGui.TableHeadersRow();

        var filter = (filtered ? _filteredPairFilter : _pausedPairFilter).Trim();
        var pairs = filtered ? _pairManager.EnumerateOnlinePairs() : _pairManager.PairsWithGroups.Keys.Where(pair => pair.IsPaused);
        foreach (var pair in pairs)
        {
            var filterReasons = pair.AppearanceFilterReasons;
            string reason;
            if (filtered)
            {
                if (filterReasons == AppearanceFilterReason.None || (selectedFeature != AppearanceFilterReason.None && !filterReasons.HasFlag(selectedFeature)))
                {
                    continue;
                }

                reason = string.Empty;
                foreach (var (feature, name) in FilteringFeatures)
                {
                    if ((filterReasons & feature) != AppearanceFilterReason.None)
                    {
                        var label = feature == AppearanceFilterReason.Temporary && pair.TemporaryAppearanceFilterReason is { Length: > 0 } temporaryReason ? temporaryReason : name;
                        reason = reason.Length == 0 ? label : $"{reason}, {label}";
                    }
                }
            }
            else
            {
                var pauseReason = pair.GetPauseReason();
                if (selectedReason != null && !string.Equals(pauseReason, selectedReason, StringComparison.Ordinal))
                {
                    continue;
                }

                var pauseNote = _serverConfigurationManager.GetPauseNoteForUid(pair.UserData.UID);
                reason = string.IsNullOrWhiteSpace(pauseNote) ? pauseReason : pauseNote;
            }

            var user = pair.UserData;
            var displayName = (filtered ? pair.PlayerName : user.Alias) ?? string.Empty;
            if (filter.Length > 0 && !user.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !reason.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (usePairColor, pairColor) = _uiSharedService.GetPairNameColorForUiList(pair, filterReasons);
            ImGui.TableNextRow();
            // UID
            ImGui.TableNextColumn();
            var rowStartY = ImGui.GetCursorPosY();

            ImGui.AlignTextToFramePadding();
            using (ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor))
            {
                ImGui.TextUnformatted(user.UID);
            }
            UiSharedService.CopyUidOnClick(user.UID);
            UiSharedService.AttachPairNameToolTip(pair, filterReasons, "Click to copy");

            // Name or alias
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            using (ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor))
            {
                UiSharedService.TextWrapped(displayName);
            }
            UiSharedService.AttachPairNameToolTip(pair, filterReasons);
            var rowEndY = ImGui.GetCursorPosY();

            // Reason
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            UiSharedService.TextWrapped(reason);
            rowEndY = MathF.Max(rowEndY, ImGui.GetCursorPosY());

            // Actions
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            using (ImRaii.Disabled(filtered && !pair.CanForceLoadAppearance))
            {
                if (ImGui.Button($"{action}##{user.UID}"))
                {
                    if (filtered)
                    {
                        pair.ForceLoadAppearance(addOverrides: false);
                    }
                    else
                    {
                        Mediator.Publish(new UnPauseMessage(user, false));
                    }
                }
            }

            // Row highlighting
            if (TableHelper.SRowhovered(rowStartY, MathF.Max(rowEndY, ImGui.GetCursorPosY())))
            {
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            }
        }
    }

    private void DrawPermissions()
    {
        using var imGuiUid = ImRaii.PushId("permissions");
        var headerStart = ImGui.GetCursorPos();
        ImGui.SetCursorPosY(headerStart.Y - 8f * ImGuiHelpers.GlobalScale);
        _uiSharedService.BigText("Permissions Matrix");
        ImGuiHelpers.ScaledDummy(2f);
        ImGui.Separator();

        UiSharedService.ColorTextWrapped("Checking Preferred Permissions means Syncshells won't overwrite permissions, such as pause/unpause.", ImGuiColors.DalamudRed);
        UiSharedService.ColorTextWrapped("Checking the permission boxes means disabling that permission.", ImGuiColors.DalamudYellow);
        UiSharedService.TextWrapped("Both sides must have the permission enabled for it to take effect on either side.");
        UiSharedService.TextWrapped("This means, make sure you uncheck the box and click save to enable permissions with the paired player.");
        UiSharedService.TextWrapped("If any of their permissions are red, that means they need to unpause you to make it work.");
        ImGuiHelpers.ScaledDummy(2f);

        var shouldUpdate = false;
        var now = DateTime.UtcNow;

        if ((now - _lastUpdate).TotalSeconds > 5)
        {
            _lastUpdate = now;
            shouldUpdate = true;
        }

        if (shouldUpdate)
        {
            var allPairs = _pairManager.PairsWithGroups.ToDictionary(k => k.Key, k => k.Value);
            bool FilterVisibleUsers(KeyValuePair<Pair, List<GroupFullInfoDto>> u) => u.Key.IsVisible;
            _cachedVisiblePairs = ImmutablePairList(allPairs.Where(FilterVisibleUsers));
        }

        foreach (var p in _cachedVisiblePairs)
        {
            var uid = p.UserData.UID;
            if (!_edited.TryGetValue(uid, out var existing))
                _edited[uid] = p.UserPair.OwnPermissions.DeepClone();
        }

        var stillVisible = new HashSet<string>(_cachedVisiblePairs.Select(p => p.UserData.UID), StringComparer.Ordinal);
        var toRemove = _edited.Keys.Where(k => !stillVisible.Contains(k)).ToList();
        foreach (var k in toRemove) _edited.Remove(k);

        var allVisiblePairs = _cachedVisiblePairs;

        var style = ImGui.GetStyle();
        float footerH = ImGui.GetFrameHeight() + style.FramePadding.Y * 6f * ImGuiHelpers.GlobalScale;
        float tableH = MathF.Max(0f, ImGui.GetContentRegionAvail().Y - footerH);

        using var pad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * ImGuiHelpers.GlobalScale, 4f * ImGuiHelpers.GlobalScale));
        using (var table = ImRaii.Table("permMatrix", 9, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
             | ImGuiTableFlags.NoHostExtendX, new Vector2(0, tableH)))
        {
            if (table)
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("Alias", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("Preferred", ImGuiTableColumnFlags.WidthStretch, .8f);
                ImGui.TableSetupColumn("Disable Sounds", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("Disable Animations", ImGuiTableColumnFlags.WidthStretch, 1.8f);
                ImGui.TableSetupColumn("Disable VFX", ImGuiTableColumnFlags.WidthStretch, 1.2f);
                ImGui.TableSetupColumn("Their Sounds", ImGuiTableColumnFlags.WidthStretch, 1.2f);
                ImGui.TableSetupColumn("Their Animations", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("Their VFX", ImGuiTableColumnFlags.WidthStretch, 1.2f);
                ImGui.TableHeadersRow();

                foreach (var pair in allVisiblePairs)
                {
                    var uid = pair.UserData.UID;
                    if (!_edited.TryGetValue(uid, out var edit)) continue;

                    var other = pair.UserPair.OtherPermissions;
                    bool otherSound = other.IsDisableSounds();
                    bool otherAnimations = other.IsDisableAnimations();
                    bool otherVfx = other.IsDisableVFX();

                    bool pref = edit.IsSticky();
                    bool ownSound = edit.IsDisableSounds();
                    bool ownAnimations = edit.IsDisableAnimations();
                    bool ownVfx = edit.IsDisableVFX();

                    var filterReasons = pair.AppearanceFilterReasons;
                    var (usePairColor, pairColor) = _uiSharedService.GetPairNameColorForUiList(pair, filterReasons);

                    // Track change for state
                    bool changed = false;

                    float rowStartHeightStart = ImGui.GetCursorPosY();
                    ImGui.TableNextRow();

                    // UID
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    using var targetColor = ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor);
                    ImGui.TextUnformatted(uid);
                    targetColor.Dispose();
                    UiSharedService.CopyUidOnClick(pair.UserData.UID);
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons, "Click to copy");

                    // Alias
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    using var aliasColor = ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor);
                    ImGui.TextUnformatted(pair.UserData.Alias ?? "");
                    aliasColor.Dispose();
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons);

                    // Preferred
                    ImGui.TableNextColumn();
                    if (CenteredCheckbox($"##pref_{uid}", ref pref))
                    {
                        edit.SetSticky(pref);
                        changed = true;
                    }
                    UiSharedService.AttachToolTip("Set Preferred permissions status");

                    // Own — Sounds
                    ImGui.TableNextColumn();
                    if (CenteredCheckbox($"##ownS_{uid}", ref ownSound))
                    {
                        edit.SetDisableSounds(ownSound);
                        changed = true;
                    }
                    UiSharedService.AttachToolTip("Disable Sounds (yours for this pair)");

                    // Own — Animations
                    ImGui.TableNextColumn();
                    if (CenteredCheckbox($"##ownA_{uid}", ref ownAnimations))
                    {
                        edit.SetDisableAnimations(ownAnimations);
                        changed = true;
                    }
                    UiSharedService.AttachToolTip("Disable Animations (yours for this pair)");

                    // Own — VFX
                    ImGui.TableNextColumn();
                    if (CenteredCheckbox($"##ownV_{uid}", ref ownVfx))
                    {
                        edit.SetDisableVFX(ownVfx);
                        changed = true;
                    }
                    UiSharedService.AttachToolTip("Disable VFX (yours for this pair)");

                    // Other - Sounds
                    ImGui.TableNextColumn();
                    CenteredBooleanIcon(!otherSound, false);
                    UiSharedService.AttachToolTip("Other side: sounds are " + (otherSound ? "disabled" : "enabled"));

                    // Other — Animations
                    ImGui.TableNextColumn();
                    CenteredBooleanIcon(!otherAnimations, false);
                    UiSharedService.AttachToolTip("Other side: animations are " + (otherAnimations ? "disabled" : "enabled"));

                    // Other — VFX
                    ImGui.TableNextColumn();
                    CenteredBooleanIcon(!otherVfx, false);
                    UiSharedService.AttachToolTip("Other side: VFX are " + (otherVfx ? "disabled" : "enabled"));

                    // Row highlighting
                    if (TableHelper.SRowhovered(rowStartHeightStart, ImGui.GetCursorPosY()))
                    {
                        var color = ImGui.GetColorU32(ImGuiCol.HeaderHovered);
                        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, color);
                    }

                    if (changed)
                        _edited[uid] = edit;
                }
            }
        }

        ImGui.BeginChild("permFooter", new Vector2(0, 0), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        {
            float right = ImGui.GetWindowContentRegionMax().X;
            float left = ImGui.GetWindowContentRegionMin().X;
            float saveW = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Save, "Save");
            float revW = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Undo, "Revert");
            float w = saveW + style.ItemSpacing.X + revW;

            ImGui.SetCursorPosX(MathF.Max(left, right - w));

            // Bottom action bar
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(2f);

            // Compute changed entries only
            var changed = new Dictionary<string, UserPermissions>(StringComparer.Ordinal);
            foreach (var pair in allVisiblePairs)
            {
                var uid = pair.UserData.UID;
                if (!_edited.TryGetValue(uid, out var edit)) continue;
                if (!PermissionsEqual(edit, pair.UserPair.OwnPermissions))
                    changed[uid] = edit;
            }

            var hasChanges = changed.Count > 0;

            using (ImRaii.Disabled(!hasChanges))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, $"Save ({changed.Count})"))
                {
                    var payload = new Dictionary<string, UserPermissions>(changed, StringComparer.Ordinal);

                    _ = _apiController.SetBulkPermissions(new(payload, new(StringComparer.Ordinal)
                    )).ContinueWith((_) => Mediator.Publish(new RedrawNameplateMessage()));
                }
            }
            UiSharedService.AttachToolTip("Apply all edited permissions");

            ImGui.SameLine();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Revert All"))
            {
                _edited.Clear();
                foreach (var p in allVisiblePairs)
                    _edited[p.UserData.UID] = p.UserPair.OwnPermissions.DeepClone();
            }
            UiSharedService.AttachToolTip("Discard all unsaved changes");

            if (hasChanges)
            {
                ImGui.SameLine();
                UiSharedService.ColorText("Changes must be saved before taking effect.", ImGuiColors.DalamudYellow);
            }
        }
        ImGui.EndChild();
    }

    private void DrawFPS()
    {
        var fps = (int)_dalamudUtilService.FPSCounter;
        var fpsText = $"FPS: {fps}";
        var fpsWidth = ImGui.GetContentRegionMax();
        var fpsTextSize = ImGui.CalcTextSize("fpsText").X;
        ImGui.SetCursorPos(new(fpsWidth.X - fpsTextSize - 60f * ImGuiHelpers.GlobalScale, 30f));
        _uiSharedService.BigText(fpsText);
    }

    private void DrawMetric(string text, bool warning = false)
    {
        ImGui.AlignTextToFramePadding();
        if (string.Equals(text, "--", StringComparison.Ordinal))
        {
            using (_uiSharedService.IconFont.Push())
            using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
            {
                TableHelper.CText(FontAwesomeIcon.QuestionCircle.ToIconString());
            }
            UiSharedService.AttachToolTip("Not yet loaded");

            return;
        }

        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, warning);
        TableHelper.CText(text);
    }

    private static bool CenteredCheckbox(string id, ref bool value)
    {
        var colW = ImGui.GetColumnWidth();
        var box = ImGui.GetFrameHeight();
        var x = ImGui.GetCursorPosX();
        ImGui.SetCursorPosX(x + MathF.Max(0f, (colW - box) * 0.5f));
        return ImGui.Checkbox(id, ref value);
    }

    private static void CenterInCell(float itemWidth)
    {
        var colW = ImGui.GetColumnWidth();
        var x = ImGui.GetCursorPosX();
        var off = MathF.Max(0f, (colW - itemWidth) * 0.5f);
        ImGui.SetCursorPosX(x + off);
    }

    private void CenteredBooleanIcon(bool ok, bool invert = false)
    {
        CenterInCell(ImGui.GetFrameHeight());
        _uiSharedService.BooleanToColoredIcon(ok, invert);
    }
}
