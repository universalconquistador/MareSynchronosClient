using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.WebAPI.SignalR.Utils;
using System.Numerics;

namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private UiNav.Tab<SyncTabs>? _selectedTabSync;

    private IReadOnlyList<UiNav.Tab<SyncTabs>>? _syncTabs;
    private IReadOnlyList<UiNav.Tab<SyncTabs>> SyncTabsList => _syncTabs ??=
    [
        new(SyncTabs.Zone, "ZoneSync", DrawSyncZone),
        new(SyncTabs.Broadcast, "Broadcasts", DrawSyncBroadcast),
        new(SyncTabs.PairLoading, "Pair Loading", DrawPairLoading),
        new(SyncTabs.Music, "Sync Music", DrawSyncMusic),
        new(SyncTabs.Duty, "Sync Pause", DrawDutyPause),
        new(SyncTabs.Filter, "Filtering", DrawSyncFilter),
        new(SyncTabs.AddonPlugins, "Addon Plugins", DrawAddonPlugins),
    ];

    private enum SyncTabs
    {
        Zone,
        Broadcast,
        PairLoading,
        Music,
        Duty,
        Filter,
        AddonPlugins
    }

    private string PlayerName => _uiShared.PlayerName;

    private void DrawSyncSettings()
    {
        _lastTab = "zone";

        _selectedTabSync = UiNav.DrawTabsUnderline(_theme, SyncTabsList, _selectedTabSync, _uiShared.IconFont);
            
        using var child = ImRaii.Child("##panel", new Vector2(0, 0), false);

        _selectedTabSync.TabAction.Invoke();
    }

    private void DrawSyncZone()
    {
        _uiShared.BigText("ZoneSync");
        ImGuiHelpers.ScaledDummy(2);
        if (!_zoneSyncConfigService.Current.UserHasConfirmedWarning)
        {
            ImGui.Separator();
            _uiShared.BigText("READ THIS! YOU ARE RESPONSIBLE FOR YOUR ACTIONS!", ImGuiColors.DalamudRed);
            UiSharedService.ColorTextWrapped("This feature enables joining server controlled syncshells AUTOMATICALLY.", ImGuiColors.DalamudRed);
            UiSharedService.ColorTextWrapped("You should NOT enable this feature if you are unwilling to self-moderate and pause others.", ImGuiColors.DalamudRed);
            UiSharedService.ColorTextWrapped("Using this feature to break PlayerSync ToS will result in a ban from PlayerSync.", ImGuiColors.DalamudRed);
            ImGui.Dummy(new Vector2(10));

            // Use the windowing system to store the values
            var storage = ImGui.GetStateStorage();
            var timerId = ImGui.GetID("WarningTimer##PairingSettings");
            var tickTime = storage.GetInt(timerId);
            var countId = ImGui.GetID("WarningCounter##PairingSettings");
            var endCount = storage.GetInt(countId);

            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now - tickTime > 1 && endCount < 11)
            {
                storage.SetInt(timerId, now);
                endCount++;
                storage.SetInt(countId, endCount);
            }

            if (endCount < 11)
            {
                ImGui.BeginDisabled();
                ImGui.Button($"I Understand and Confirm ({11 - endCount})");
                ImGui.EndDisabled();
            }
            else
            {
                using (ImRaii.Disabled(!UiSharedService.ShiftPressed()))
                {
                    if (ImGui.Button("I Understand and Confirm"))
                    {
                        _zoneSyncConfigService.Current.UserHasConfirmedWarning = true;
                        _zoneSyncConfigService.Save();
                    }
                    UiSharedService.AttachToolTip("Hold SHIFT and click to confirm.");
                }
            }
            ImGui.Dummy(new Vector2(10));
            ImGui.Separator();
            ImGui.Dummy(new Vector2(10));
        }

        UiSharedService.ColorTextWrapped("Read these rules before proceeding:", ImGuiColors.DalamudRed);
        UiSharedService.TextWrapped("1) You are responsible for your conduct and should self-moderate your appearance and actions.");
        UiSharedService.TextWrapped("2) Pause unwanted user pairs as needed.");
        UiSharedService.TextWrapped("3) No nuisance behavior (crashing people, taking up entire screen, etc.)");
        UiSharedService.TextWrapped("4) All player actions are subject to the PlayerSync Terms of Service.");
        ImGuiHelpers.ScaledDummy(5f);
        UiSharedService.ColorTextWrapped("Absolutely no kitten mods, bestiality, or politically/racially offensive mods in ZoneSync.", UiSharedService.ColorRGBWave());
        ImGuiHelpers.ScaledDummy(5f);

        bool warningConfirmed = !_zoneSyncConfigService.Current.UserHasConfirmedWarning;
        ImGui.BeginDisabled(warningConfirmed);

        bool enableGroupZoneSyncJoining = _zoneSyncConfigService.Current.EnableGroupZoneSyncJoining;
        bool zoneSyncPerChara = _zoneSyncConfigService.Current.ZoneSyncEnabledPerCharacter.ContainsKey(PlayerName);
        bool zoneSyncEnabled = zoneSyncPerChara ? _zoneSyncConfigService.Current.ZoneSyncEnabledPerCharacter[PlayerName] : enableGroupZoneSyncJoining;

        using (ImRaii.Disabled(_globalControlCountdown > 0 && !zoneSyncEnabled))
        {
            if (ImGui.Checkbox("Enable automatic joining of zone-based syncshells.", ref zoneSyncEnabled))
            {
                if (!zoneSyncEnabled)
                {
                    _ = GlobalControlCountdown(5);
                }
                Mediator.Publish(new GroupZoneSetEnableState(zoneSyncEnabled));
                _zoneSyncConfigService.Current.EnableGroupZoneSyncJoining = zoneSyncEnabled;
                _zoneSyncConfigService.Current.ZoneSyncEnabledPerCharacter[PlayerName] = zoneSyncEnabled;
                _zoneSyncConfigService.Save();
            }
            if (_globalControlCountdown != 0 && !zoneSyncEnabled)
            {
                UiSharedService.AttachToolTip("You can enable ZoneSync again in " + _globalControlCountdown + " seconds.");
            }
        }

        ImGuiHelpers.ScaledDummy(5f);
        ImGui.TextUnformatted("ZoneSync Allowed Areas:");
        ImGui.Indent();
        
        bool enableFieldSync = _zoneSyncConfigService.Current.EnableFieldSync;
        bool enableResidentialSync = _zoneSyncConfigService.Current.EnableResidentialSync;
        bool enableTownSync = _zoneSyncConfigService.Current.EnableTownSync;
        bool enableDungeonSync = _zoneSyncConfigService.Current.EnableDungeonSync;
        bool enablePvpSync = _zoneSyncConfigService.Current.EnablePvpSync;
        
        var zoneSyncBlockStart = ImGui.GetCursorScreenPos();
        var style = ImGui.GetStyle();
        using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(style.IndentSpacing * 0.5f, style.CellPadding.Y)))
        {
            using var areas = ImRaii.Table("##ZoneSyncAllowedAreas", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoSavedSettings);
            if (areas)
            {
                using var disabled = ImRaii.Disabled(_globalControlCountdown > 0 && zoneSyncEnabled);
                ImGui.TableNextColumn();
                if (ImGui.Checkbox("Open Fields", ref enableFieldSync))
                {
                    _zoneSyncConfigService.Current.EnableFieldSync = enableFieldSync;
                    _zoneSyncConfigService.Save();
                    if (zoneSyncEnabled) _ = GlobalControlCountdown(5);
                    Mediator.Publish(new GroupZoneSyncUpdateMessage());
                }
                _uiShared.DrawHelpText("Outdoor zones in the game.");
                ImGui.TableNextColumn();
                if (ImGui.Checkbox("Residential", ref enableResidentialSync))
                {
                    _zoneSyncConfigService.Current.EnableResidentialSync = enableResidentialSync;
                    _zoneSyncConfigService.Save();
                    if (zoneSyncEnabled) _ = GlobalControlCountdown(5);
                    Mediator.Publish(new GroupZoneSyncUpdateMessage());
                }
                _uiShared.DrawHelpText("Any area inside or containing player housing.");
                ImGui.TableNextColumn();
                if (ImGui.Checkbox("Towns", ref enableTownSync))
                {
                    _zoneSyncConfigService.Current.EnableTownSync = enableTownSync;
                    _zoneSyncConfigService.Save();
                    if (zoneSyncEnabled) _ = GlobalControlCountdown(5);
                    Mediator.Publish(new GroupZoneSyncUpdateMessage());
                }
                _uiShared.DrawHelpText("All major towns in the game.");
                ImGui.TableNextColumn();
                if (ImGui.Checkbox("Dungeons", ref enableDungeonSync))
                {
                    _zoneSyncConfigService.Current.EnableDungeonSync = enableDungeonSync;
                    _zoneSyncConfigService.Save();
                    if (zoneSyncEnabled) _ = GlobalControlCountdown(5);
                    Mediator.Publish(new GroupZoneSyncUpdateMessage());
                }
                _uiShared.DrawHelpText("Dungeons, Trials, Raids, etc...");
                ImGui.TableNextColumn();
                if (ImGui.Checkbox("PvP", ref enablePvpSync))
                {
                    _zoneSyncConfigService.Current.EnablePvpSync = enablePvpSync;
                    _zoneSyncConfigService.Save();
                    if (zoneSyncEnabled) _ = GlobalControlCountdown(5);
                    Mediator.Publish(new GroupZoneSyncUpdateMessage());
                }
                _uiShared.DrawHelpText("Frontlines, Rival Wings, and Crystalline Conflict.");
            }
        }
        if (_globalControlCountdown != 0 && zoneSyncEnabled &&
            ImGui.IsMouseHoveringRect(zoneSyncBlockStart, new Vector2(zoneSyncBlockStart.X + ImGui.GetContentRegionAvail().X, ImGui.GetCursorScreenPos().Y)))
            ImGui.SetTooltip("Wait a moment before changing...");
        
        ImGui.Unindent();
        ImGuiHelpers.ScaledDummy(5f);

        ImGui.TextColoredWrapped(ImGuiColors.DalamudYellow, "Setting this too low may not give your PC enough time to unload/load other players.");
        var zoneSyncJoinDelay = _zoneSyncConfigService.Current.ZoneJoinDelayTime;
        ImGui.SetNextItemWidth(400); // TODO: Fix non scaling
        if (ImGui.SliderInt("ZoneSync Join Delay", ref zoneSyncJoinDelay, 5, 30))
        {
            _zoneSyncConfigService.Current.ZoneJoinDelayTime = zoneSyncJoinDelay;
            _zoneSyncConfigService.Save();
        }
        _uiShared.DrawHelpText("Set the wait time in seconds between entering a zone and joining a ZoneSync." + UiSharedService.TooltipSeparator + "Increase this if you have pairing issues after zoning.");

        ImGuiHelpers.ScaledDummy(5f);

        ImGui.TextWrapped("ZoneSync filters apply to ZoneSync-only pairs (not direct pairs or pairs from Syncshells.)");
        UiSharedService.ColorTextWrapped("Changing these options will redraw all visible pairs around you.", ImGuiColors.DalamudRed);

        bool filterSounds = _zoneSyncConfigService.Current.ZoneSyncFilterSounds;
        bool filterVfx = _zoneSyncConfigService.Current.ZoneSyncFilterVfx;
        bool filterAnimations = _zoneSyncConfigService.Current.ZoneSyncFilterAnimations;

        if (ImGui.Checkbox("Filter out modded sounds##ZoneSync", ref filterSounds))
        {
            _zoneSyncConfigService.Current.ZoneSyncFilterSounds = filterSounds;
            _zoneSyncConfigService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("Prevent the loading of modded sounds for players only paired via ZoneSync.");

        if (ImGui.Checkbox("Filter out modded vfx##ZoneSync", ref filterVfx))
        {
            _zoneSyncConfigService.Current.ZoneSyncFilterVfx = filterVfx;
            _zoneSyncConfigService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("Prevent the loading of modded VFX for players only paired via ZoneSync.");

        if (ImGui.Checkbox("Filter out modded animations##ZoneSync", ref filterAnimations))
        {
            _zoneSyncConfigService.Current.ZoneSyncFilterAnimations = filterAnimations;
            _zoneSyncConfigService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("Prevent the loading of modded animations for players only paired via ZoneSync.");

        ImGuiHelpers.ScaledDummy(5f);
        UiSharedService.TextWrapped("ZoneSync Synchshell permissions are based on your Default Permission Settings.");
        UiSharedService.TextWrapped("Permissions can be found under Settings > Service > Privacy & Access > Permissions.");

        ImGui.EndDisabled();
    }

    private void DrawSyncBroadcast()
    {
        _uiShared.BigText("Broadcasts");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("Viewing Broadcast Syncshells is on by default. You can find active broadcasts in the Nearby Broadcast section of the Main UI.");
        UiSharedService.TextWrapped("To enable broadcasting of a Syncshell, use the Syncshell menu next to the Syncshell name in the main UI list of Syncshells.");
        ImGuiHelpers.ScaledDummy(5f);
        var showBroadcastingSyncshells = _configService.Current.ListenForBroadcasts;
        if (ImGui.Checkbox("Show Available Broadcasts", ref showBroadcastingSyncshells))
        {
            if (showBroadcastingSyncshells) _broadcastManager.StartListening();
            else _broadcastManager.StopListening();

            _configService.Current.ListenForBroadcasts = showBroadcastingSyncshells;
            _configService.Save();
        }
        UiSharedService.AttachToolTip(
            showBroadcastingSyncshells
                ? "Click to turn OFF broadcast features." + UiSharedService.TooltipSeparator + "Stops showing nearby Syncshell broadcasts."
                : "Click to turn ON broadcast features." + UiSharedService.TooltipSeparator + "Shows Syncshells broadcasting in your location for easy joining."
        );
    }

    private void DrawPairLoading()
    {
        _uiShared.BigText("Pair Loading");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("These settings affect how pairs get loaded.");
        ImGui.Dummy(new Vector2(10));

        _uiShared.HeaderText("General");
        var config = _configService.Current;
        int maxConcurrent = config.MaxConcurrentApplications;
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

        ImGuiHelpers.ScaledDummy(5f);
        _uiShared.HeaderText("Experimental");
        bool redraw = config.UseExperimentalRedrawHandler;
        if (ImGui.Checkbox("Use experimental redraw handler to reduce redraws", ref redraw))
        {
            config.UseExperimentalRedrawHandler = redraw;
            _configService.Save();
            _pairManager.RefreshDjPriority();
        }
        _uiShared.DrawHelpText("This option limits the redraws required when a pair changes mod settings/their appearance.");
    }

    private string _djSoundToAdd = string.Empty;
    private string? _selectedDjSound;

    private void DrawDjSoundFiles()
    {
        ImGuiHelpers.ScaledDummy(5f);
        _uiShared.BigText("Additional DJ Sound Files");
        UiSharedService.TextWrapped("Add exact scd filenames such as mycoolsong.scd to detect DJs the next time a song starts.");

        var config = _playerPerformanceConfigService.Current;
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##djSoundFile", ref _djSoundToAdd, 256);
        ImGui.SameLine();
        var name = _djSoundToAdd.Trim();
        bool valid = name.Length > 4 && name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) && !name.AsSpan().ContainsAny("\\/:*?\"<>|");
        using (ImRaii.Disabled(!valid || _performanceConfigurationManager.IsDjSound(name)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add sound file"))
            {
                config.AdditionalDjSoundFiles = [.. config.AdditionalDjSoundFiles, name];
                _playerPerformanceConfigService.Save();
                _djSoundToAdd = string.Empty;
            }
        }

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var list = ImRaii.ListBox("DJ sound files"))
        {
            if (list)
            {
                foreach (var file in config.AdditionalDjSoundFiles)
                {
                    if (ImGui.Selectable(file, string.Equals(file, _selectedDjSound, StringComparison.OrdinalIgnoreCase)))
                    {
                        _selectedDjSound = file;
                    }
                }
            }
        }

        using (ImRaii.Disabled(_selectedDjSound == null))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected sound file"))
            {
                config.AdditionalDjSoundFiles = Array.FindAll(config.AdditionalDjSoundFiles, file => !string.Equals(file, _selectedDjSound, StringComparison.OrdinalIgnoreCase));
                _playerPerformanceConfigService.Save();
                _selectedDjSound = null;
            }
        }
    }

    private void DrawSyncMusic()
    {
        var config = _configService.Current;
        bool redraw = config.UseExperimentalRedrawHandler;
        using (ImRaii.Group())
        using (ImRaii.Disabled(!redraw))
        {
            _uiShared.BigText("Sync Music");
            ImGuiHelpers.ScaledDummy(2);
            UiSharedService.ColorTextWrapped("These settings are experimental as this system is a WIP and subject to change.", ImGuiColors.DalamudRed);
            ImGui.Dummy(new Vector2(10));
            bool audio = config.UseExperimentalAudio;
            if (ImGui.Checkbox("Use experimental audio system for sync DJs", ref audio))
            {
                config.UseExperimentalAudio = audio;
                _configService.Save();
                _pairManager.RefreshDjPriority();
            }
            UiSharedService.TextWrapped("This should reduce/eliminate redraws when sync DJs swap songs if and only if the scd is the only change. Dance emote or VFX changes will still issue a redraw.");

            ImGuiHelpers.ScaledDummy(5f);
            bool autoReload = _ipcManager.Glamourer.AutoReloadGearEnabled;
            using (ImRaii.Disabled(!audio || !autoReload))
            {
                bool autoPlay = config.AutoPlaySongOnTrackSelection;
                if (ImGui.Checkbox("DJ Live Playback Mode (Sync DJ only)", ref autoPlay))
                {
                    config.AutoPlaySongOnTrackSelection = autoPlay;
                    _configService.Save();
                }
                if (redraw)
                {
                    UiSharedService.AttachToolTip(audio
                        ? "DJ Live Playback Mode requires Auto-Reload Gear in Glamourer."
                        : "Enable the experimental audio system for sync DJs to use DJ Live Playback Mode.");
                }
                _uiShared.DrawHelpText("Auto play song on track selection in Penumbra without needing to redraw self.");

                UiSharedService.TextWrapped("Selecting this option will auto start the music track for you the moment you select it in your Penumbra mod (if emote is active). " +
                    "With the Glamourer \"Auto-Reload Gear\" option enabled, this will also start playing immediatley for paired uses as well. Basically, this means what you hear is what " +
                    "they get, without needing to redraw self to update the listened music track.");
            }

            ImGuiHelpers.ScaledDummy(5f);
            using (ImRaii.Disabled(!audio))
            {
                bool disableVisuals = config.DisableDjVisualEffects;
                if (ImGui.Checkbox("Hide DJ Visual Effects (Viewer only)", ref disableVisuals))
                {
                    config.DisableDjVisualEffects = disableVisuals;
                    _configService.Save();
                }

                _uiShared.DrawHelpText("Hide VFX from users marked as a sync DJ.");
                ImGuiHelpers.ScaledDummy(5f);
                _uiShared.DrawClearSyncDjButton(_pairManager);
                DrawDjSoundFiles();
            }
        }

        if (!redraw)
        {
            UiSharedService.AttachToolTip("Enable \"Use experimental redraw handler to reduce redraws\" under Sync Settings > Pair Loading to use Sync Music.");
        }
    }

    private void DrawDutyPause()
    {
        bool disableSyncDuringDuty = _configService.Current.DisableSyncDuringDuty; bool disableSyncDuringPvP = _configService.Current.DisableSyncDuringPvP;
        bool isPausingPerformance = _configService.Current.AutoPauseDataApplicationWhenPerforming;
        bool IsBoundByDuty = _dalamudUtilService.IsBoundByDuty;
        bool IsBoundByPvP = _dalamudUtilService.IsBoundByPvP;
        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;

        _uiShared.BigText("Sync Pause");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("These settings will disable syncing under certain conditions.");
        ImGui.Dummy(new Vector2(10));
        if (ImGui.Checkbox("Auto disconnect when bound by duty", ref disableSyncDuringDuty))
        {
            if (isConnectingOrConnected && !_serverConfigurationManager.CurrentServer.FullPause && IsBoundByDuty && disableSyncDuringDuty)
            {
                Mediator.Publish(new PauseSyncMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsBoundByDuty)));
            }
            else if (!isConnectingOrConnected && _serverConfigurationManager.CurrentServer.FullPause && IsBoundByDuty && !disableSyncDuringDuty)
            {
                Mediator.Publish(new ResumeSyncMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsBoundByDuty)));
            }

            _configService.Current.DisableSyncDuringDuty = disableSyncDuringDuty;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This option will disconnect from the service upon entering a duty and reconnect when you leave the instance.");

        if (ImGui.Checkbox("Auto disconnect when in PvP", ref disableSyncDuringPvP))
        {
            if (isConnectingOrConnected && !_serverConfigurationManager.CurrentServer.FullPause && IsBoundByPvP && disableSyncDuringPvP)
            {
                Mediator.Publish(new PauseSyncMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsBoundByPvP)));
            }
            else if (!isConnectingOrConnected && _serverConfigurationManager.CurrentServer.FullPause && IsBoundByPvP && !disableSyncDuringPvP)
            {
                Mediator.Publish(new ResumeSyncMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsBoundByPvP)));
            }

            _configService.Current.DisableSyncDuringPvP = disableSyncDuringPvP;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This option will disconnect from the service upon entering PVP and reconnect when you leave the instance.");

        if (ImGui.Checkbox("Pause data applications while in performance mode", ref isPausingPerformance))
        {
            _configService.Current.AutoPauseDataApplicationWhenPerforming = isPausingPerformance;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This option will stop loading new pairs while you are in performance mode.");
    }

    private void DrawSyncFilter()
    {
        bool filterSounds = _configService.Current.FilterSounds;
        bool filterVfx = _configService.Current.FilterVfx;
        bool filterAnimations = _configService.Current.FilterAnimations;
        bool filterTeleports = _configService.Current.FilterModdedTeleports;
        bool filterInvalidFiles = _configService.Current.EnableValidationChecks;
        bool filterMods = _configService.Current.FilterMods;
        bool filterDirectPairs = _configService.Current.DoFilteringBidirectionDirectPairs;
        bool filterMinionsAndMounts = _configService.Current.FilterMinionsAndMounts;
        bool filterPets = _configService.Current.FilterPets;

        _uiShared.BigText("Filtering");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("These options do NOT change your per-pair permissions. Think of these as global overrides you can toggle on/off.");
        UiSharedService.TextWrapped("You will not see the filtered sfx/ani/vfx for other players, but they will still be able to see you (if permissions allow).");
        UiSharedService.ColorTextWrapped("Changing these options may redraw affected visible pairs.", ImGuiColors.DalamudRed);
        ImGuiHelpers.ScaledDummy(5f);
        if (ImGui.Checkbox("Filter out modded sounds", ref filterSounds))
        {
            _configService.Current.FilterSounds = filterSounds;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("This setting will prevent modded sounds from being heard.");
        if (ImGui.Checkbox("Filter out modded vfx", ref filterVfx))
        {
            _configService.Current.FilterVfx = filterVfx;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("This setting will prevent modded vfx from being displayed.");
        if (ImGui.Checkbox("Filter out modded animations", ref filterAnimations))
        {
            _configService.Current.FilterAnimations = filterAnimations;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("This setting will prevent modded animations from being displayed.");
        if (ImGui.Checkbox("Filter out modded teleports", ref filterTeleports))
        {
            _configService.Current.FilterModdedTeleports = filterTeleports;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage(FilteringType.Teleports));
        }
        _uiShared.DrawHelpText("This setting will prevent modded teleports from being displayed.");
        if (ImGui.Checkbox("Filter out modded minions and mounts (also affects Fashion Accessories)", ref filterMinionsAndMounts))
        {
            _configService.Current.FilterMinionsAndMounts = filterMinionsAndMounts;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("This setting will prevent modded minions and mounts from being displayed. (Also affects Fashion Accessories.)");
        if (ImGui.Checkbox("Filter out modded pets", ref filterPets))
        {
            _configService.Current.FilterPets = filterPets;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage());
        }
        _uiShared.DrawHelpText("This setting will prevent modded pets from being displayed.");

        Ui.DrawHorizontalRule(_theme);

        if (ImGui.Checkbox("Filter out broken files that are likely to cause the game to crash", ref filterInvalidFiles))
        {
            _configService.Current.EnableValidationChecks = filterInvalidFiles;
            _configService.Save();
        }
        _uiShared.DrawHelpText("Checks incoming files for issues that are known to cause crashes." + UiSharedService.TooltipSeparator +
            "Files filtered to prevent crashing will be noted as Warnings in the Dalamud log.");
        if (ImGui.Checkbox("Filter out all sync data (make others appear vanilla)", ref filterMods))
        {
            _configService.Current.FilterMods = filterMods;
            _configService.Save();
            Mediator.Publish(new FilteringSettingChangeMessage(FilteringType.ModFiltering));
        }
        _uiShared.DrawHelpText("This setting will prevent all mods from other players from loading." + UiSharedService.TooltipSeparator +
            "Note: This does NOT prevent others from seeing your mods.");
        UiSharedService.ColorTextWrapped("This does NOT prevent others from seeing your mods.", ImGuiColors.DalamudYellow);

        Ui.DrawHorizontalRule(_theme);
        // Overrides

        if (ImGui.Checkbox("Include filtering of direct pairs", ref filterDirectPairs))
        {
            _configService.Current.DoFilteringBidirectionDirectPairs = filterDirectPairs;
            _configService.Save();
            bool hasOtherFilters = filterAnimations || filterTeleports || filterSounds || filterVfx || filterMinionsAndMounts || filterPets;
            if (filterMods || hasOtherFilters)
            {
                Mediator.Publish(new FilteringSettingChangeMessage(hasOtherFilters ? FilteringType.All : FilteringType.ModFiltering));
            }
        }

        _uiShared.BigText("Override UIDs");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("The entries in the list below will not have filtering applied.");
        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##filteroverrideuids", ref _uidToAddForOverrideFilter, 20);
        ImGui.SameLine();
        var uidToAdd = _uidToAddForOverrideFilter.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(uidToAdd)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to overrides"))
            {
                var pair = _pairManager.GetOnlineUserPairs().FirstOrDefault(u => string.Equals(u.UserData.UID, uidToAdd, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(u.UserData.Alias, uidToAdd, StringComparison.OrdinalIgnoreCase));

                _performanceConfigurationManager.ChangeOverride(PairOverrideList.ModFiltering, pair?.UserData ?? new(uidToAdd), add: true);
                _uidToAddForOverrideFilter = string.Empty;
            }
        }
        var overrideList = _performanceConfigurationManager.GetOverrides(PairOverrideList.ModFiltering);
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("UID Filter Overrides"))
        {
            if (lb)
            {
                for (int i = 0; i < overrideList.Count; i++)
                {
                    bool shouldBeSelected = string.Equals(_selectedOverrideFilterEntry, overrideList[i], StringComparison.Ordinal);
                    if (ImGui.Selectable(overrideList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedOverrideFilterEntry = overrideList[i];
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedOverrideFilterEntry == null || !overrideList.Contains(_selectedOverrideFilterEntry, StringComparer.Ordinal)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID") && _selectedOverrideFilterEntry is { } pairId)
            {
                var pair = _pairManager.GetOnlineUserPairs().FirstOrDefault(u => string.Equals(u.UserData.UID, pairId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(u.UserData.Alias, pairId, StringComparison.OrdinalIgnoreCase));

                _performanceConfigurationManager.ChangeOverride(PairOverrideList.ModFiltering, pair?.UserData ?? new(pairId), add: false);
                _selectedOverrideFilterEntry = null;
            }
        }
    }

    private void DrawAddonPlugins()
    {
        _uiShared.BigText("Addon Plugins");
        ImGuiHelpers.ScaledDummy(2);
        UiSharedService.TextWrapped("Addon Plugins may have feature support or settings to affect PlayerSync behavior.");
        ImGui.Dummy(new Vector2(10));

        bool enableStageFeatures = _stageConfigService.Current.EnableStageFeatures;
        if (ImGui.Checkbox("Enable stage features", ref enableStageFeatures))
        {
            _stageConfigService.Current.EnableStageFeatures = enableStageFeatures;
            _stageConfigService.Save();
            Mediator.Publish(new StageSettingsChangedMessage());
        }
        _uiShared.DrawHelpText("Shows the stages you are subscribed to.");
    }
}
