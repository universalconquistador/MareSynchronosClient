using Dalamud.Bindings.ImGui;
using Dalamud.Game.Config;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.VramTools;
using System.Numerics;
using MareSynchronos.MareConfiguration.Models;

namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private UiNav.Tab<PerformanceTabs>? _selectedTabPerformance;
    private string _uidToAddForVisibilityOverride = string.Empty;
    private string? _selectedVisibilityOverride;
    private long _nextAdaptiveUsageRefresh;
    private (string Device, string Vram, string Ram, string Pairs) _adaptiveUsageText;
    private (long Total, int Percent, string? Info) _dedicatedVramInfo;
    private (long Total, int Percent, string? Info) _sharedMemoryInfo;
    private (long Total, int Percent, string? Info) _systemMemoryInfo;

    private volatile bool _displayLimitsDirty = true;
    private readonly (SystemConfigOption Option, string Label, (uint Value, string Text)[] Choices, int Selected)[] _displayLimits =
    [
        (SystemConfigOption.DisplayObjectLimitType2, "Character and Object Quantity", [(0, "Automatic"), (1, "Maximum"), (2, "High"), (3, "Normal"), (4, "Low"), (5, "Minimum")], -1),
        (SystemConfigOption.DynamicAroundRangeMode, "Character Display Range", [(2, "Maximum"), (1, "Extended"), (0, "Normal")], -1),
        (SystemConfigOption.DisplayHouseIndoorPcLimitType, "Characters Displayed in Housing Areas", [(2, "Maximum"), (1, "Normal"), (0, "Minimum")], -1),
    ];

    private IReadOnlyList<UiNav.Tab<PerformanceTabs>>? _performanceTabs;
    private IReadOnlyList<UiNav.Tab<PerformanceTabs>> PerformanceTabsList => _performanceTabs ??=
        [
            new(PerformanceTabs.AdaptiveVisibility, "Adaptive Pair Visibility", DrawAdaptivePairVisibility),
            new(PerformanceTabs.Texture, "Texture Compression", DrawPerformanceTextureCompression),
            new(PerformanceTabs.Threshold, "Threshold Pausing", DrawPerformanceThresholdPausing),
            new(PerformanceTabs.Height, "Height Pausing", DrawAutoHeightPausing),
            new(PerformanceTabs.GameSettings, "Game Settings", DrawGameSettings),
        ];

    private enum PerformanceTabs
    {
        AdaptiveVisibility,
        Texture,
        Threshold,
        Height,
        GameSettings
    }

    private void DrawPerformanceSettings()
    {
        _lastTab = "Performance";

        _selectedTabPerformance = UiNav.DrawTabsUnderline(_theme, PerformanceTabsList, _selectedTabPerformance, _uiShared.IconFont);

        using var child = ImRaii.Child("##panel", new Vector2(0, 0), false);

        _selectedTabPerformance.TabAction.Invoke();
    }

    private void OnSystemConfigChanged(object? sender, ConfigChangeEvent change)
    {
        if (change.Option is SystemConfigOption.DisplayObjectLimitType2 or SystemConfigOption.DynamicAroundRangeMode or SystemConfigOption.DisplayHouseIndoorPcLimitType)
        {
            _displayLimitsDirty = true;
        }
    }

    private void DrawAdaptivePairVisibility()
    {
        var config = _playerPerformanceConfigService.Current;
        _uiShared.BigText("Adaptive Pair Visibility");
        ImGuiHelpers.ScaledDummy(2);
        var memory = _dataManager.DeviceStats;
        DrawAdaptiveUsage(memory);

        //ImGuiHelpers.ScaledDummy(5f);
        ImGuiHelpers.ScaledDummy(2);
        _uiShared.HeaderText("Appearance Filtering");
        UiSharedService.TextWrapped("Automatically filter pair mods to save system resources. Direct pairs and active DJs load first, followed by friends, party and alliance members, then nearby players. " +
            "Filtered pairs will appear \"greyed out\" in the UI lists, but they will keep syncing other addons.");

        bool enabled = config.EnableAdaptivePairVisibility;
        bool changed = ImGui.Checkbox("Enable Adaptive Pair Visibility", ref enabled);
        if (changed)
        {
            config.EnableAdaptivePairVisibility = enabled;
            if (enabled)
            {
                _dataManager.RefreshAdaptiveVisibility();
            }
        }

        using (ImRaii.PushIndent(2))
        using (ImRaii.Disabled(!enabled))
        {
            bool filterDirectPairs = config.ApplyAdaptiveFilteringToDirectPairs;
            if (ImGui.Checkbox("Also apply filtering to direct pairs", ref filterDirectPairs))
            {
                config.ApplyAdaptiveFilteringToDirectPairs = filterDirectPairs;
                changed = true;
            }
            _uiShared.DrawHelpText("If enabled, APV will also filter direct pairs to limit system resources.");

            bool enableDuringInstancedContent = config.EnableAdaptivePairVisibilityDuringInstancedContent;
            if (ImGui.Checkbox("Enable during instanced content", ref enableDuringInstancedContent))
            {
                config.EnableAdaptivePairVisibilityDuringInstancedContent = enableDuringInstancedContent;
                changed = true;
            }
            _uiShared.DrawHelpText("This will enable APV during instances such as PvP, dungeons, raids, etc.");
        }

        ImGuiHelpers.ScaledDummy(5f);
        using (ImRaii.Disabled(!enabled))
        {
            _uiShared.HeaderText("Pair Limits");
            UiSharedService.TextWrapped("Direct pairs, active DJs and visibility overrides count toward the limit. Active DJs and visibility overrides are exempt from APV and can exceed the limit. " +
                "Direct pairs can exceed it when direct pair filtering is off. Set the limit to 0 for unlimited pairs.");
            int frequency = config.PairVisibilityUpdateFrequencySeconds;
            ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
            using (var combo = ImRaii.Combo("Pair visibility update frequency", $"{frequency}s"))
            {
                if (combo)
                {
                    foreach (int seconds in AdaptiveVisibilityUpdateIntervals)
                    {
                        if (ImGui.Selectable($"{seconds}s", seconds == frequency))
                        {
                            config.PairVisibilityUpdateFrequencySeconds = seconds;
                            changed = true;
                        }
                    }
                }
            }
            _uiShared.DrawHelpText("This is the refresh interval in which APV will make decissions to filter or unfilter pairs. This keeps players from flipping between modded and vanilla every frame, etc.");

            int maxLoaded = Math.Clamp(config.MaxLoadedPairs, 0, 100);
            ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
            if (ImGui.SliderInt("Max loaded pairs", ref maxLoaded, 0, 100, "%d", ImGuiSliderFlags.AlwaysClamp))
            {
                config.MaxLoadedPairs = maxLoaded;
                changed = true;
            }
            _uiShared.DrawHelpText("For those that really want to control the exact number of loaded pairs. Memory thresholds are better.");

            ImGuiHelpers.ScaledDummy(5f);
            _uiShared.HeaderText("Memory Limits");
            UiSharedService.TextWrapped("Usage includes all processes on the GPU running the game. APV considers shared GPU memory and the system memory reserve only when Max dedicated VRAM is set to 100% and dedicated usage exceeds 90%. Set Max shared GPU memory to 0% to disable the shared memory limit and allowance.");
            long sharedTotal = memory?.SharedTotalBytes ?? 0;
            long ramTotal = memory?.TotalPhysicalBytes ?? 0;
            var (maxVram, maxShared, minAvailableRam) = _performanceConfigurationManager.GetAdaptiveMemoryPercentages();
            if (DrawAdaptiveMemorySlider("Max dedicated VRAM", ref maxVram, memory?.DedicatedTotalBytes ?? 0, ref _dedicatedVramInfo, minimum: 1))
            {
                config.MaxPairLoadingVramPercent = maxVram;
                changed = true;
            }
            _uiShared.DrawHelpText("The total onboard VRAM of your GPU.");

            string? sharedMemoryTooltip = maxVram == 100 ? null : "Shared GPU memory only applies if Max VRAM is set to 100%";
            if (DrawAdaptiveMemorySlider("Max shared GPU memory", ref maxShared, sharedTotal, ref _sharedMemoryInfo, disabledTooltip: sharedMemoryTooltip))
            {
                config.MaxPairLoadingSharedMemoryPercent = maxShared;
                changed = true;
            }
            _uiShared.DrawHelpText(sharedMemoryTooltip ?? "The amount of system memory allowed to be used by your GPU before APV filtering kicks in.");

            string? systemMemoryTooltip = maxVram == 100 ? null : "Min available system memory only applies if Max VRAM is set to 100%";
            if (DrawAdaptiveMemorySlider("Min available system memory", ref minAvailableRam, ramTotal, ref _systemMemoryInfo, disabledTooltip: systemMemoryTooltip))
            {
                config.MinPairLoadingFreeMemoryPercent = minAvailableRam;
                changed = true;
            }
            _uiShared.DrawHelpText(systemMemoryTooltip ?? "Dropping below this much free system memory will cause APV filtering to kick in.");
        }

        if (changed)
        {
            _playerPerformanceConfigService.Save();
        }

        DrawVisibilityOverrides();
    }

    private void DrawAdaptiveUsage(VramSystemData? systemData)
    {
        long now = Environment.TickCount64;
        if (now >= _nextAdaptiveUsageRefresh)
        {
            _nextAdaptiveUsageRefresh = now + 1000; // refresh every 1000ms not every frame
            _dataManager.RequestDeviceStatsRefresh();
            if (systemData != null)
            {
                string gameVram = systemData.GameDedicatedUsedBytes.HasValue ? UiSharedService.ByteToString(systemData.GameDedicatedUsedBytes.Value) : "Unavailable";
                _adaptiveUsageText.Device = $"Device: {systemData.AdapterName}";
                _adaptiveUsageText.Vram = $"VRAM (ffxiv / GPU / total): {gameVram} / {UiSharedService.ByteToString(systemData.DedicatedUsedBytes)} / {UiSharedService.ByteToString(systemData.DedicatedTotalBytes)}  |  Shared: {UiSharedService.ByteToString(systemData.SharedUsedBytes)} / {UiSharedService.ByteToString(systemData.SharedTotalBytes)}";
                _adaptiveUsageText.Ram = $"RAM (available / total): {UiSharedService.ByteToString(systemData.AvailablePhysicalBytes)} / {UiSharedService.ByteToString(systemData.TotalPhysicalBytes)}";
            }
            else
            {
                _adaptiveUsageText.Device = "Device: Unavailable";
                _adaptiveUsageText.Vram = "VRAM: Unavailable";
                _adaptiveUsageText.Ram = "RAM: Unavailable";
            }

            int pairsWithData = 0;
            int apvFilteredPairs = 0;
            foreach (var pair in _pairManager.GetVisiblePairs())
            {
                if (!pair.HasCachedData)
                {
                    continue;
                }

                pairsWithData++;
                if (pair.IsFilteredByAdaptiveVisibility)
                {
                    apvFilteredPairs++;
                }
            }

            _adaptiveUsageText.Pairs = $"Filtered pairs (APV filtered / pairs with data): {apvFilteredPairs} / {pairsWithData}";
        }

        ImGui.TextUnformatted(_adaptiveUsageText.Device);
        UiSharedService.TextWrapped(_adaptiveUsageText.Vram);
        ImGui.TextUnformatted(_adaptiveUsageText.Ram);
        ImGui.TextUnformatted(_adaptiveUsageText.Pairs);
    }

    private static bool DrawAdaptiveMemorySlider(string label, ref int percent, long total, ref (long Total, int Percent, string? Info) data, int minimum = 0, string? disabledTooltip = null)
    {
        if (data.Info == null || data.Total != total || data.Percent != percent)
        {
            string caption = total > 0 ? $"{label} ({UiSharedService.ByteToString(total * percent / 100)} / {UiSharedService.ByteToString(total)})###{label}" : $"{label}###{label}";
            data = (total, percent, caption);
        }
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);

        using var disabled = ImRaii.Disabled(disabledTooltip != null);
        bool changed = ImGui.SliderInt(data.Info, ref percent, minimum, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp);
        if (disabledTooltip != null)
        {
            UiSharedService.AttachToolTip(disabledTooltip);
        }

        return changed;
    }

    private void DrawVisibilityOverrides()
    {
        ImGuiHelpers.ScaledDummy(5f);
        _uiShared.BigText("Override Visibility");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("Pairs in this list will never be subject to APV filtering.");

        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##visibilityoverrideuids", ref _uidToAddForVisibilityOverride, 20);
        ImGui.SameLine();
        var uidToAdd = _uidToAddForVisibilityOverride.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(uidToAdd)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to overrides"))
            {
                if (_performanceConfigurationManager.ChangeOverride(PairOverrideList.PairVisibility, new(uidToAdd), add: true))
                {
                    Mediator.Publish(new AdaptiveVisibilityChangedMessage());
                }
                _uidToAddForVisibilityOverride = string.Empty;
            }
        }

        var overrides = _performanceConfigurationManager.GetOverrides(PairOverrideList.PairVisibility);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var list = ImRaii.ListBox("UID overrides"))
        {
            if (list)
            {
                for (int i = 0; i < overrides.Count; i++)
                {
                    var uid = overrides[i];
                    if (ImGui.Selectable(uid + "##" + i, string.Equals(_selectedVisibilityOverride, uid, StringComparison.Ordinal)))
                    {
                        _selectedVisibilityOverride = uid;
                    }
                }
            }
        }

        using (ImRaii.Disabled(_selectedVisibilityOverride == null))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID") && _selectedVisibilityOverride != null)
            {
                if (_performanceConfigurationManager.ChangeOverride(PairOverrideList.PairVisibility, new(_selectedVisibilityOverride), add: false))
                {
                    Mediator.Publish(new AdaptiveVisibilityChangedMessage());
                }
                _selectedVisibilityOverride = null;
            }
        }

        ImGui.Dummy(new Vector2(10));
    }

    private static readonly int[] AdaptiveVisibilityUpdateIntervals = [15, 30, 60, 120];

    private void DrawPerformanceTextureCompression()
    {
        _uiShared.BigText("Auto Texture Compression");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("Options for using the PlayerSync servers' automatically-compressed versions of players' uncompressed textures.");
        UiSharedService.ColorTextWrapped("Conversion to BC7 does not happen on your PC. There is no negative performance impact in using this feature.", ImGuiColors.DalamudYellow);
        UiSharedService.TextWrapped("This option applies to texture downloads for other players, you should still compress your own mods as well.");
        ImGui.Dummy(new Vector2(10));
        ImGui.Text("Automatic Compression Mode");
        using (ImRaii.PushIndent())
        {
            var textureCompressionMode = _playerPerformanceConfigService.Current.TextureCompressionModeOrDefault;
            _uiShared.DrawHelpText("The PlayerSync server automatically compresses uncompressed textures from other players. Here you can opt to use these compressed textures when available.");

            if (ImGui.RadioButton("Always use source quality", ref textureCompressionMode, MareConfiguration.Configurations.CompressedAlternateUsage.AlwaysSourceQuality))
            {
                _playerPerformanceConfigService.Current.TextureCompressionMode = textureCompressionMode;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("Downloads and applies the exact textures uploaded by other players, even if uncompressed.\nThis is the the same behavior as before server compression was introduced.\n\nThis choice uses more bandwidth, storage, and VRAM.");

            if (ImGui.RadioButton("Use automatically compressed textures for new downloads", ref textureCompressionMode, MareConfiguration.Configurations.CompressedAlternateUsage.CompressedNewDownloads))
            {
                _playerPerformanceConfigService.Current.TextureCompressionMode = textureCompressionMode;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("Downloads and applies automatically-compressed versions of other players' uncompressed textures, unless the original texture has already been downloaded.\n\nThis choice saves bandwidth, storage, and VRAM, but only with new downloads.");

            if (ImGui.RadioButton("Always use automatically compressed textures", ref textureCompressionMode, MareConfiguration.Configurations.CompressedAlternateUsage.AlwaysCompressed))
            {
                _playerPerformanceConfigService.Current.TextureCompressionMode = textureCompressionMode;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("Downloads and applies automatically-compressed versions of other players' uncompressed textures.\n\nThis choice saves the most bandwidth, storage, and VRAM, but it does not clear out any uncompressed textures that have been already downloaded.");
        }

        _uiShared.BigText("Override UIDs");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("The entries in the list below will always use source quality.");
        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##overrideuids", ref _uidToAddForOverride, 20);
        ImGui.SameLine();
        var uidToAdd = _uidToAddForOverride.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(uidToAdd)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to overrides"))
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoTextureCompression, new(uidToAdd), add: true);
                _uidToAddForOverride = string.Empty;
            }
        }
        var overrideList = _performanceConfigurationManager.GetOverrides(PairOverrideList.AutoTextureCompression);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("UID overrides"))
        {
            if (lb)
            {
                for (int i = 0; i < overrideList.Count; i++)
                {
                    bool shouldBeSelected = string.Equals(_selectedOverrideEntry, overrideList[i], StringComparison.Ordinal);
                    if (ImGui.Selectable(overrideList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedOverrideEntry = overrideList[i];
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedOverrideEntry == null || !overrideList.Contains(_selectedOverrideEntry, StringComparer.Ordinal)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID") && _selectedOverrideEntry != null)
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoTextureCompression, new(_selectedOverrideEntry), add: false);
                _selectedOverrideEntry = null;
            }
        }

        ImGui.Dummy(new Vector2(10));
    }

    private void DrawPerformanceThresholdPausing()
    {
        _uiShared.BigText("Auto Threshold Pausing");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("Configure options to warn and/or pause players exceeding your performance thresholds.");
        ImGui.Dummy(new Vector2(10));
        bool showPerformanceIndicator = _playerPerformanceConfigService.Current.ShowPerformanceIndicator;
        if (ImGui.Checkbox("Show performance indicator", ref showPerformanceIndicator))
        {
            _playerPerformanceConfigService.Current.ShowPerformanceIndicator = showPerformanceIndicator;
            _playerPerformanceConfigService.Save();
        }
        _uiShared.DrawHelpText("Will show a performance indicator when players exceed defined thresholds in PlayerSync's UI." + Environment.NewLine + "Will use warning thresholds.");
        bool warnOnExceedingThresholds = _playerPerformanceConfigService.Current.WarnOnExceedingThresholds;
        if (ImGui.Checkbox("Warn on loading in players exceeding performance thresholds", ref warnOnExceedingThresholds))
        {
            _playerPerformanceConfigService.Current.WarnOnExceedingThresholds = warnOnExceedingThresholds;
            _playerPerformanceConfigService.Save();
        }
        _uiShared.DrawHelpText("PlayerSync will print a warning in chat once per session of meeting those people. Will not warn on players with preferred permissions.");
        using (ImRaii.Disabled(!warnOnExceedingThresholds && !showPerformanceIndicator))
        {
            using var indent = ImRaii.PushIndent(2);
            var warnOnPref = _playerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds;
            if (ImGui.Checkbox("Warn/Indicate also on players with preferred permissions", ref warnOnPref))
            {
                _playerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds = warnOnPref;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("PlayerSync will also print warnings and show performance indicator for players where you enabled preferred permissions. If warning in general is disabled, this will not produce any warnings.");
        }
        using (ImRaii.Disabled(!showPerformanceIndicator && !warnOnExceedingThresholds))
        {
            var vram = _playerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB;
            var tris = _playerPerformanceConfigService.Current.TrisWarningThresholdThousands;
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("Warning VRAM threshold", ref vram))
            {
                _playerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB = vram;
                _playerPerformanceConfigService.Save();
            }
            ImGui.SameLine();
            ImGui.Text("(MiB)");
            _uiShared.DrawHelpText("Limit in MiB of approximate VRAM usage to trigger warning or performance indicator on UI." + UiSharedService.TooltipSeparator
                + "Default: 375 MiB");
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("Warning Triangle threshold", ref tris))
            {
                _playerPerformanceConfigService.Current.TrisWarningThresholdThousands = tris;
                _playerPerformanceConfigService.Save();
            }
            ImGui.SameLine();
            ImGui.Text("(thousand triangles)");
            _uiShared.DrawHelpText("Limit in approximate used triangles from mods to trigger warning or performance indicator on UI." + UiSharedService.TooltipSeparator
                + "Default: 165 thousand");
        }
        ImGui.Dummy(new Vector2(10));
        bool autoPause = _playerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds;
        bool filterPairData = _playerPerformanceConfigService.Current.FilterPairDataExceedingThresholds;
        bool autoPauseEveryone = _playerPerformanceConfigService.Current.AutoPausePlayersWithPreferredPermissionsExceedingThresholds;
        bool notifyOnPause = _playerPerformanceConfigService.Current.WarnOnPausedExceedingThresholds;
        if (ImGui.Checkbox("Automatically pause players exceeding thresholds", ref autoPause))
        {
            _playerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds = autoPause;
            _playerPerformanceConfigService.Save();
            if (!autoPause)
            {
                foreach (var pair in _pairManager.GetOnlineUserPairs().Where(pair => pair.IsFilteredByThreshold))
                {
                    Mediator.Publish(new ReapplyCachedPairDataMessage(pair, ForceApplyMods: false, DoAppearanceChecking: true));
                }

                Mediator.Publish(new UnpauseByReasonMessage(PauseReason.ThresholdVram, PauseReason.ThresholdTriangles));
            }
        }
        _uiShared.DrawHelpText("Applies the thresholds below to pairs without preferred permissions. Turn it off to restore pairs paused or filtered by these thresholds.");
        using (ImRaii.Disabled(!autoPause))
        {
            using var indent = ImRaii.PushIndent(2);
            if (ImGui.Checkbox("Filter pair data vs fully pausing", ref filterPairData))
            {
                _playerPerformanceConfigService.Current.FilterPairDataExceedingThresholds = filterPairData;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("Filters appearance mod data while a pair exceeds either threshold. Other addons still sync. A later glam within thresholds will still apply.");
            if (ImGui.Checkbox("Warn when an automatic performance threshold is triggered", ref notifyOnPause))
            {
                _playerPerformanceConfigService.Current.WarnOnPausedExceedingThresholds = notifyOnPause;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("PlayerSync will warn when a pair is automatically paused or starts being filtered.");
            if (ImGui.Checkbox("Apply automatic thresholds to players with preferred permissions", ref autoPauseEveryone))
            {
                _playerPerformanceConfigService.Current.AutoPausePlayersWithPreferredPermissionsExceedingThresholds = autoPauseEveryone;
                _playerPerformanceConfigService.Save();
            }
            _uiShared.DrawHelpText("Applies the selected action to pairs with preferred permissions as well.");
            var vramAuto = _playerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB;
            var trisAuto = _playerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands;
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("Auto Pause VRAM threshold", ref vramAuto))
            {
                _playerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB = vramAuto;
                _playerPerformanceConfigService.Save();
            }
            ImGui.SameLine();
            ImGui.Text("(MiB)");
            _uiShared.DrawHelpText("VRAM usage above this limit triggers the selected action." + UiSharedService.TooltipSeparator + "Default: 550 MiB");
            ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("Auto Pause Triangle threshold", ref trisAuto))
            {
                _playerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands = trisAuto;
                _playerPerformanceConfigService.Save();
            }
            ImGui.SameLine();
            ImGui.Text("(thousand triangles)");
            _uiShared.DrawHelpText("Triangle count above this limit triggers the selected action." + UiSharedService.TooltipSeparator + "Default: 250 thousand");
        }
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _uiShared.DrawCombo("Auto Pause Duration##autoPauseThreshold", [
            PauseDuration.ThirtyMinutes,
                PauseDuration.FourHours,
                PauseDuration.EightHours,
                PauseDuration.Indefinitely
        ],
        (s) => s switch
        {
            PauseDuration.ThirtyMinutes => "Pause for 30 minutes",
            PauseDuration.FourHours => "Pause for 4 hours",
            PauseDuration.EightHours => "Pause for 8 hours",
            PauseDuration.Indefinitely => "Indefinitely",
            _ => throw new NotSupportedException()
        }, (s) =>
        {
            _playerPerformanceConfigService.Current.PauseDurationAutoPauseExceedingThresholds = s;
            _playerPerformanceConfigService.Save();
        }, PauseDuration.Indefinitely);
        _uiShared.DrawHelpText("Applies to fully paused pairs. Pairs paused indefinitely require a manual unpause.");

        ImGui.Dummy(new Vector2(10));
        _uiShared.BigText("Whitelisted UIDs");
        UiSharedService.TextWrapped("The entries below are exempt from performance warnings and automatic threshold actions.");
        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##ignoreuid", ref _uidToAddForIgnore, 20);
        ImGui.SameLine();
        var uidToAdd = _uidToAddForIgnore.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(uidToAdd)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to whitelist"))
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoThresholdPausing, new(uidToAdd), add: true);
                _uidToAddForIgnore = string.Empty;
            }
        }
        var playerList = _performanceConfigurationManager.GetOverrides(PairOverrideList.AutoThresholdPausing);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("UID whitelist"))
        {
            if (lb)
            {
                for (int i = 0; i < playerList.Count; i++)
                {
                    bool shouldBeSelected = string.Equals(_selectedEntry, playerList[i], StringComparison.Ordinal);
                    if (ImGui.Selectable(playerList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedEntry = playerList[i];
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedEntry == null || !playerList.Contains(_selectedEntry, StringComparer.Ordinal)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID") && _selectedEntry != null)
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoThresholdPausing, new(_selectedEntry), add: false);
                _selectedEntry = null;
            }
        }

        ImGui.Dummy(new Vector2(10));
    }

    private void DrawAutoHeightPausing()
    {
        var maxHeightManual = _playerPerformanceConfigService.Current.MaxHeightManual;
        var maxHeightActual = _playerPerformanceConfigService.Current.MaxHeightAbsolute;
        var maxHeightMultiplier = _playerPerformanceConfigService.Current.MaxHeightMultiplier;
        var shouldPauseHeight = _playerPerformanceConfigService.Current.AutoPausePlayersExceedingHeightThresholds;
        var shouldNotifyOnHeight = _playerPerformanceConfigService.Current.WarnOnAutoHeightExceedingThreshold;
        var noAutoPausePairs = _playerPerformanceConfigService.Current.NoAutoPauseDirectPairs;
        var notifyOnPausedHeightThreshold = _playerPerformanceConfigService.Current.WarnOnPausedAutoHeightExceedingThreshold;

        _uiShared.BigText("Auto Height Pausing");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("Configure auto pausing for players based on their scaled height.");
        ImGui.Dummy(new Vector2(10));

        if (ImGui.Checkbox("Warn on loading player who exceed your height thresholds", ref shouldNotifyOnHeight))
        {
            _playerPerformanceConfigService.Current.WarnOnAutoHeightExceedingThreshold = shouldNotifyOnHeight;
            _playerPerformanceConfigService.Save();
        }

        if (ImGui.Checkbox("Auto pause players exceeding thresholds", ref shouldPauseHeight))
        {
            _playerPerformanceConfigService.Current.AutoPausePlayersExceedingHeightThresholds = shouldPauseHeight;
            _playerPerformanceConfigService.Save();
            if (shouldPauseHeight)
            {
                Mediator.Publish(new FilteringSettingChangeMessage());
            }
            else
            {
                Mediator.Publish(new UnpauseByReasonMessage(PauseReason.ThresholdHeight));
            }
        }
        UiSharedService.ColorTextWrapped("Toggle this feature off/on again after changing values to refresh pairs immediately.", ImGuiColors.DalamudRed);

        if (ImGui.Checkbox("Don't auto pause direct pairs exceeding thresholds", ref noAutoPausePairs))
        {
            _playerPerformanceConfigService.Current.NoAutoPauseDirectPairs = noAutoPausePairs;
            _playerPerformanceConfigService.Save();
            if (!noAutoPausePairs && shouldPauseHeight)
            {
                Mediator.Publish(new FilteringSettingChangeMessage());
            }
        }

        if (ImGui.Checkbox("Warn when automatically pausing a pair##height", ref notifyOnPausedHeightThreshold))
        {
            _playerPerformanceConfigService.Current.WarnOnPausedAutoHeightExceedingThreshold = notifyOnPausedHeightThreshold;
            _playerPerformanceConfigService.Save();
        }
        _uiShared.DrawHelpText("PlayerSync will print a warning in chat when a player is paused for exceeding a threshold.");

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _uiShared.DrawCombo("Auto Pause Duration##autoPauseHeight", [
                PauseDuration.ThirtyMinutes,
                PauseDuration.FourHours,
                PauseDuration.EightHours,
                PauseDuration.Indefinitely
            ],
            (s) => s switch
            {
                PauseDuration.ThirtyMinutes => "Pause for 30 minutes",
                PauseDuration.FourHours => "Pause for 4 hours",
                PauseDuration.EightHours => "Pause for 8 hours",
                PauseDuration.Indefinitely => "Indefinitely",
                _ => throw new NotSupportedException()
            }, (s) =>
            {
                _playerPerformanceConfigService.Current.PauseDurationAutoPauseExceedingHeightThresholds = s;
                _playerPerformanceConfigService.Save();
            }, PauseDuration.Indefinitely);
        _uiShared.DrawHelpText("Pairs paused indefinitely require a manual unpause unless unpaused via a Syncshell resume.");

        ImGui.Dummy(new Vector2(4));
        UiSharedService.ColorTextWrapped("Values are scaled by race and M/F vanilla defaults.", ImGuiColors.DalamudYellow);
        UiSharedService.ColorTextWrapped("Set slider to 100% to pause anyone not vanilla height.", ImGuiColors.DalamudYellow);

        using (ImRaii.Disabled(maxHeightManual))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Pause players above ");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(130f * ImGuiHelpers.GlobalScale);
            if (ImGui.SliderFloat("##max", ref maxHeightMultiplier, 100.0f, 500.0f, "%.0f%%"))
            {
                _playerPerformanceConfigService.Current.MaxHeightMultiplier = maxHeightMultiplier;
                _playerPerformanceConfigService.Save();
            }
            ImGui.SameLine();
            ImGui.TextUnformatted("their normal max height.");
        }

        if (ImGui.Checkbox("Manually set max height threshold applied to all players", ref maxHeightManual))
        {
            _playerPerformanceConfigService.Current.MaxHeightManual = maxHeightManual;
            _playerPerformanceConfigService.Save();
        }
        _uiShared.DrawHelpText("This will effectivley pause all players beyond a specified height.");

        using (ImRaii.Disabled(!maxHeightManual))
        {
            using var ident = ImRaii.PushIndent(2);
            bool changedImperial = false;
            bool changedMetric = false;
            int _maxHeightCm = _playerPerformanceConfigService.Current.MaxHeightAbsolute;
            CmToFeetInches(_maxHeightCm, out var _maxHeightFeet, out var _maxHeightInches);

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Max height:");
            ImGui.SameLine();

            // Feet
            ImGui.SetNextItemWidth(40 * ImGuiHelpers.GlobalScale);
            changedImperial |= ImGui.InputInt("##maxFeet", ref _maxHeightFeet);
            ImGui.SameLine();
            ImGui.TextUnformatted("feet");

            ImGui.SameLine();

            // Inches
            ImGui.SetNextItemWidth(40 * ImGuiHelpers.GlobalScale);
            changedImperial |= ImGui.InputInt("##maxInches", ref _maxHeightInches);
            ImGui.SameLine();
            ImGui.TextUnformatted("inches or");

            ImGui.SameLine();

            // Centimeters
            ImGui.SetNextItemWidth(40 * ImGuiHelpers.GlobalScale);
            changedMetric |= ImGui.InputInt("##maxCm", ref _maxHeightCm);
            ImGui.SameLine();
            ImGui.TextUnformatted("cm");

            if (changedImperial)
            {
                if (_maxHeightFeet < 0) _maxHeightFeet = 0;
                if (_maxHeightInches < 0) _maxHeightInches = 0;

                int totalInches = _maxHeightFeet * 12 + _maxHeightInches;
                if (totalInches < 0) totalInches = 0;

                _maxHeightFeet = totalInches / 12;
                _maxHeightInches = totalInches % 12;
                _maxHeightCm = FeetInchesToCm(_maxHeightFeet, _maxHeightInches);

                _playerPerformanceConfigService.Current.MaxHeightAbsolute = _maxHeightCm;
                _playerPerformanceConfigService.Save();
            }
            else if (changedMetric)
            {
                if (_maxHeightCm < 0) _maxHeightCm = 0;

                _playerPerformanceConfigService.Current.MaxHeightAbsolute = _maxHeightCm;
                _playerPerformanceConfigService.Save();
            }
        }

        //UiSharedService.ColorTextWrapped("Paused pairs must be manually unpaused.", ImGuiColors.DalamudYellow);
        ImGui.Dummy(new Vector2(10));

        _uiShared.BigText("Whitelisted UIDs");
        UiSharedService.TextWrapped("The entries in the list below will be ignored for all warnings and auto HEIGHT pause operations.");
        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##ignoreheightuid", ref _uidToAddForHeightIgnore, 20);
        ImGui.SameLine();
        var uidToAdd = _uidToAddForHeightIgnore.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(uidToAdd)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to Whitelist"))
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoHeightPausing, new(uidToAdd), add: true);
                _uidToAddForHeightIgnore = string.Empty;
            }
        }
        var playerHeightList = _performanceConfigurationManager.GetOverrides(PairOverrideList.AutoHeightPausing);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("UID Whitelist"))
        {
            if (lb)
            {
                for (int i = 0; i < playerHeightList.Count; i++)
                {
                    bool shouldBeSelected = string.Equals(_selectedHeightEntry, playerHeightList[i], StringComparison.Ordinal);
                    if (ImGui.Selectable(playerHeightList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedHeightEntry = playerHeightList[i];
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedHeightEntry == null || !playerHeightList.Contains(_selectedHeightEntry, StringComparer.Ordinal)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete Selected UID") && _selectedHeightEntry != null)
            {
                _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoHeightPausing, new(_selectedHeightEntry), add: false);
                _selectedHeightEntry = null;
            }
        }
        ImGui.Dummy(new Vector2(10));
    }

    private void DrawGameSettings()
    {
        _uiShared.BigText("Game Settings");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("These settings are the exact settings from the game, listed here only for convenience as they control nothing within PlayerSync itself.");
        ImGui.Dummy(new Vector2(10));
        _uiShared.HeaderText("Display Limits");
        UiSharedService.ColorTextWrapped("Settings set to \"Automatic\" will dynamically reduce visible players when your FPS drops.", ImGuiColors.DalamudYellow);
        if (_displayLimitsDirty)
        {
            _displayLimitsDirty = false;
            foreach (ref var limit in _displayLimits.AsSpan())
            {
                limit.Selected = _gameConfig.TryGet(limit.Option, out uint value) ? Array.FindIndex(limit.Choices, choice => choice.Value == value) : -1;
            }
        }

        using var table = ImRaii.Table("##displayLimits", 2);
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Setting", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        foreach (var limit in _displayLimits)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(limit.Label);
            ImGui.TableNextColumn();
            using var id = ImRaii.PushId((int)limit.Option);
            using var disabled = ImRaii.Disabled(limit.Selected < 0);
            ImGui.SetNextItemWidth(Math.Min(245f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
            using var combo = ImRaii.Combo("##value", limit.Selected < 0 ? "Unavailable" : limit.Choices[limit.Selected].Text);
            if (!combo)
            {
                continue;
            }

            for (int i = 0; i < limit.Choices.Length; i++)
            {
                var choice = limit.Choices[i];
                if (ImGui.Selectable(choice.Text, i == limit.Selected) && i != limit.Selected)
                {
                    _gameConfig.Set(limit.Option, choice.Value);
                    _displayLimitsDirty = true;
                }
            }
        }
    }
}
