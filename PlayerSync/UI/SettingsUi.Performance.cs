using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.UI.ModernUi;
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

    private IReadOnlyList<UiNav.Tab<PerformanceTabs>>? _performanceTabs;
    private IReadOnlyList<UiNav.Tab<PerformanceTabs>> PerformanceTabsList => _performanceTabs ??=
        [
            new(PerformanceTabs.AdaptiveVisibility, "Adaptive Pair Visibility", DrawAdaptivePairVisibility),
            new(PerformanceTabs.Texture, "Auto Texture Compression", DrawPerformanceTextureCompression),
            new(PerformanceTabs.Threshold, "Auto Threshold Pausing", DrawPerformanceThresholdPausing),
            new(PerformanceTabs.PairLoading, "Pair Loading", DrawPairLoading),
        ];

    private enum PerformanceTabs
    {
        AdaptiveVisibility,
        Texture,
        Threshold,
        PairLoading
    }

    private void DrawPerformanceSettings()
    {
        _lastTab = "Performance";

        _selectedTabPerformance = UiNav.DrawTabsUnderline(_theme, PerformanceTabsList, _selectedTabPerformance, _uiShared.IconFont);

        using var child = ImRaii.Child("##panel", new Vector2(0, 0), false);

        _selectedTabPerformance.TabAction.Invoke();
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
        UiSharedService.TextWrapped("Automatically filter pair mod data to save system resources. Direct pairs take priority, then Friend list, then party and alliance members, then nearby players. " +
            "Filtered pairs will appear \"greyed out\" in the UI lists, but they will keep syncing other addons.");

        bool enabled = config.EnableAdaptivePairVisibility;
        bool changed = ImGui.Checkbox("Enable Adaptive Pair Visibility", ref enabled);
        if (changed)
        {
            config.EnableAdaptivePairVisibility = enabled;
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
            UiSharedService.TextWrapped("Direct pairs and visibility overrides count toward the limit. Visibility overrides can exceed it. " +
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
            _uiShared.DrawHelpText("This controls how often APV will filter or reapply the modded appearance of others.");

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
            _dataManager.RefreshAdaptiveVisibility();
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
                if (_performanceConfigurationManager.AddVisibilityOverride(uidToAdd))
                {
                    Mediator.Publish(new AdaptiveVisibilityChangedMessage());
                }
                _uidToAddForVisibilityOverride = string.Empty;
            }
        }

        _uiShared.DrawHelpText("Hint: UIDs are case sensitive.");
        var overrides = _playerPerformanceConfigService.Current.UIDsToOverrideVisibility;
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var list = ImRaii.ListBox("UID overrides"))
        {
            if (list)
            {
                for (int i = 0; i < overrides.Length; i++)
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
                if (_performanceConfigurationManager.RemoveVisibilityOverride(_selectedVisibilityOverride))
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
                if (!_playerPerformanceConfigService.Current.UIDsToOverride.Contains(uidToAdd, StringComparer.OrdinalIgnoreCase))
                {
                    _playerPerformanceConfigService.Current.UIDsToOverride.Add(uidToAdd);
                    _playerPerformanceConfigService.Save();
                }
                _uidToAddForOverride = string.Empty;
            }
        }
        _uiShared.DrawHelpText("Hint: UIDs are case sensitive.");
        var overrideList = _playerPerformanceConfigService.Current.UIDsToOverride;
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
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _playerPerformanceConfigService.Current.UIDsToOverride.Remove(_selectedOverrideEntry!);
                _selectedOverrideEntry = null;
                _playerPerformanceConfigService.Save();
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
                if (!_playerPerformanceConfigService.Current.UIDsToIgnore.Contains(uidToAdd, StringComparer.OrdinalIgnoreCase))
                {
                    _playerPerformanceConfigService.Current.UIDsToIgnore.Add(uidToAdd);
                    _playerPerformanceConfigService.Save();
                }
                _uidToAddForIgnore = string.Empty;
            }
        }
        _uiShared.DrawHelpText("Hint: UIDs are case sensitive.");
        var playerList = _playerPerformanceConfigService.Current.UIDsToIgnore;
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
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _playerPerformanceConfigService.Current.UIDsToIgnore.Remove(_selectedEntry!);
                _selectedEntry = null;
                _playerPerformanceConfigService.Save();
            }
        }

        ImGui.Dummy(new Vector2(10));
    }

    private void DrawPairLoading()
    {
        int maxConcurrent = _configService.Current.MaxConcurrentApplications;

        _uiShared.BigText("Pair Loading");
        ImGuiHelpers.ScaledDummy(2);
        ImGui.TextUnformatted("Settings here affect how Pairs get loaded.");
        ImGuiHelpers.ScaledDummy(5f);

        ImGui.TextUnformatted("Max Concurrent Applications");
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("##maxConcurrent", ref maxConcurrent, 1, 20))
        {
            if (maxConcurrent < 1 || maxConcurrent > 99)
            {
                maxConcurrent = 10;
            }
            _dataManager.MaxConcurrentApplyData = maxConcurrent;
        }
        _uiShared.DrawHelpText("This affects how many pairs you download/apply mods to at the same time." + UiSharedService.TooltipSeparator +
            "A lower number may help smooth loading and prevent lag/lockups for PCs with modest specs.");
    }
}
