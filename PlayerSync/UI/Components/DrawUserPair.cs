using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.API.Dto.User;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Models;
using MareSynchronos.UI;
using MareSynchronos.UI.Handlers;
using MareSynchronos.WebAPI;


namespace MareSynchronos.UI.Components;

public class DrawUserPair
{
    private static Pair? _lastHoverTarget;

    protected readonly ApiController _apiController;
    protected readonly IdDisplayHandler _displayHandler;
    protected readonly MareMediator _mediator;
    protected readonly List<GroupFullInfoDto> _syncedGroups;
    private readonly GroupFullInfoDto? _currentGroup;
    protected Pair _pair;
    private readonly string _id;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiSharedService;
    private readonly PlayerPerformanceConfigService _performanceConfigService;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly MareConfigService _configService;
    private readonly StageConfigService _stageConfigService;
    private readonly CharaDataManager _charaDataManager;
    private readonly IpcManager _ipcManager;
    private float _menuWidth = -1;
    private float _pauseMenuWidth = -1;
    private bool _wasHovered = false;
    private List<AddressBookEntry>? _addressBookCache;

    public DrawUserPair(string id, Pair entry, List<GroupFullInfoDto> syncedGroups,
        GroupFullInfoDto? currentGroup,
        ApiController apiController, IdDisplayHandler uIDDisplayHandler,
        MareMediator mareMediator, SelectTagForPairUi selectTagForPairUi,
        ServerConfigurationManager serverConfigurationManager,
        UiSharedService uiSharedService, PlayerPerformanceConfigService performanceConfigService,
        PerformanceConfigurationManager performanceConfigurationManager, MareConfigService mareConfigService, StageConfigService stageConfigService, CharaDataManager charaDataManager, IpcManager ipcManager)
    {
        _id = id;
        _pair = entry;
        _syncedGroups = syncedGroups;
        _currentGroup = currentGroup;
        _apiController = apiController;
        _displayHandler = uIDDisplayHandler;
        _mediator = mareMediator;
        _selectTagForPairUi = selectTagForPairUi;
        _serverConfigurationManager = serverConfigurationManager;
        _uiSharedService = uiSharedService;
        _performanceConfigService = performanceConfigService;
        _performanceConfigurationManager = performanceConfigurationManager;
        _configService = mareConfigService;
        _stageConfigService = stageConfigService;
        _charaDataManager = charaDataManager;
        _ipcManager = ipcManager;
    }

    public Pair Pair => _pair;
    public UserFullPairDto UserPair => _pair.UserPair!;

    public void DrawPairedClient()
    {
        using var id = ImRaii.PushId(GetType() + _id);
        var color = ImRaii.PushColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.FrameBgHovered), _wasHovered);
        using (ImRaii.Child(GetType() + _id, new System.Numerics.Vector2(UiSharedService.GetWindowContentRegionWidth() - ImGui.GetCursorPosX(), ImGui.GetFrameHeight())))
        {
            DrawLeftSide();
            ImGui.SameLine();
            var posX = ImGui.GetCursorPosX();
            var rightSide = DrawRightSide();
            DrawName(posX, rightSide);
            _displayHandler.DrawProfileIcon(_pair);
        }
        color.Dispose();

        _wasHovered = ImGui.IsItemHovered();

        if (_configService.Current.TargetPairsOnHover)
        {
            bool thisPairIsSelected = _lastHoverTarget?.UserData.UID == _pair.UserData.UID;
            var onHoverTargetType = _configService.Current.OnHoverTargetType;
            Pair? hoverTarget = null;

            if (_wasHovered && !thisPairIsSelected)
            {
                hoverTarget = _pair;
            }

            if ((_lastHoverTarget == null && hoverTarget != null) || (hoverTarget != null && (_lastHoverTarget?.PlayerName != hoverTarget.PlayerName)))
            {
                _lastHoverTarget = hoverTarget;
                _mediator.Publish(new TargetPairMessage(hoverTarget, onHoverTargetType));
            }

            var pairName = onHoverTargetType == TargetType.Target ? _uiSharedService.PlayerTargetName : onHoverTargetType == TargetType.SoftTarget ? _uiSharedService.PlayerSoftTargetname :
                onHoverTargetType == TargetType.FocusTarget ? _uiSharedService.PlayerFocusTargetname : string.Empty;
            if (!TableHelper.IsMouseWithinWindow() && _lastHoverTarget != null && _lastHoverTarget == _pair && !string.IsNullOrEmpty(pairName))
            {
                _lastHoverTarget = null;
                _mediator.Publish(new TargetPairMessage(null, onHoverTargetType));
            }
        }
    }

    private void DrawCommonClientMenu()
    {
        if (!_pair.IsPaused)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, "Copy UID", _menuWidth, true))
            {
                ImGui.SetClipboardText(_pair.UserPair.User.UID);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip("Copy to clipboard the UID for this user");
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.User, "Open Profile", _menuWidth, true))
            {
                _displayHandler.OpenProfile(_pair);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip("Opens the profile for this user in a new window");
        }
        if (_stageConfigService.Current.EnableStageFeatures)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.MapMarkedAlt, "Find Stages", _menuWidth, true))
            {
                _mediator.Publish(new ShowStagesForUserMessage(_pair.UserPair.User.UID));
            }
            UiSharedService.AttachToolTip("Opens the stage search window to find this user's visible stages");
        }
        if (_pair.IsVisible)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Sync, "Reload last data", _menuWidth, true))
            {
                _pair.ReapplyCachedData(forced: true);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip("This reapplies the last received character data to this character");
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.PlayCircle, "Cycle pause state", _menuWidth, true))
        {
            _ = _apiController.CyclePauseAsync(_pair.UserData);
            ImGui.CloseCurrentPopup();
        }
        if (_pair.CanForceLoadAppearance)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Download, "Force load", _menuWidth, true))
            {
                _pair.ForceLoadAppearance();
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip("Loads this pair's appearance and adds the applicable filter overrides");
        }
        DrawAddToOverridesMenu();
        ImGui.Separator();

        ImGui.TextUnformatted("Pair Permission Functions");
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.WindowMaximize, "Open Permissions Window", _menuWidth, true))
        {
            _mediator.Publish(new OpenPermissionWindow(_pair));
            ImGui.CloseCurrentPopup();
        }
        UiSharedService.AttachToolTip("Opens the Permissions Window which allows you to manage multiple permissions at once.");

        var isSticky = _pair.UserPair!.OwnPermissions.IsSticky();
        string stickyText = isSticky ? "Disable Preferred Permissions" : "Enable Preferred Permissions";
        var stickyIcon = isSticky ? FontAwesomeIcon.ArrowCircleDown : FontAwesomeIcon.ArrowCircleUp;
        if (_uiSharedService.IconTextButton(stickyIcon, stickyText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetSticky(!isSticky);
            _ = _apiController.UserSetPairPermissions(new(_pair.UserData, permissions));
        }
        UiSharedService.AttachToolTip("Preferred permissions means that this pair will not" + Environment.NewLine + " be affected by any syncshell permission changes through you.");

        string individualText = Environment.NewLine + Environment.NewLine + "Note: changing this permission will turn the permissions for this"
            + Environment.NewLine + "user to preferred permissions. You can change this behavior"
            + Environment.NewLine + "in the permission settings.";
        bool individual = !_pair.IsDirectlyPaired && _apiController.DefaultPermissions!.IndividualIsSticky;

        var isDisableSounds = _pair.UserPair!.OwnPermissions.IsDisableSounds();
        string disableSoundsText = isDisableSounds ? "Enable sound sync" : "Disable sound sync";
        var disableSoundsIcon = isDisableSounds ? FontAwesomeIcon.VolumeUp : FontAwesomeIcon.VolumeMute;
        if (_uiSharedService.IconTextButton(disableSoundsIcon, disableSoundsText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableSounds(!isDisableSounds);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        UiSharedService.AttachToolTip("Changes sound sync permissions with this user." + (individual ? individualText : string.Empty));

        var isDisableAnims = _pair.UserPair!.OwnPermissions.IsDisableAnimations();
        string disableAnimsText = isDisableAnims ? "Enable animation sync" : "Disable animation sync";
        var disableAnimsIcon = isDisableAnims ? FontAwesomeIcon.Running : FontAwesomeIcon.Stop;
        if (_uiSharedService.IconTextButton(disableAnimsIcon, disableAnimsText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableAnimations(!isDisableAnims);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        UiSharedService.AttachToolTip("Changes animation sync permissions with this user." + (individual ? individualText : string.Empty));

        var isDisableVFX = _pair.UserPair!.OwnPermissions.IsDisableVFX();
        string disableVFXText = isDisableVFX ? "Enable VFX sync" : "Disable VFX sync";
        var disableVFXIcon = isDisableVFX ? FontAwesomeIcon.Sun : FontAwesomeIcon.Circle;
        if (_uiSharedService.IconTextButton(disableVFXIcon, disableVFXText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableVFX(!isDisableVFX);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        UiSharedService.AttachToolTip("Changes VFX sync permissions with this user." + (individual ? individualText : string.Empty));
    }

    private void DrawAddToOverridesMenu()
    {
        if (!ImGui.BeginMenu("Add to Overrides"))
        {
            return;
        }

        try
        {
            var user = _pair.UserData;
            foreach (var (list, label) in PerformanceConfigurationManager.OverrideMenuItems)
            {
                if (ImGui.MenuItem(label, string.Empty, false, !_performanceConfigurationManager.HasOverride(list, user)))
                {
                    _performanceConfigurationManager.AddOverrideFromMenu(list, _pair);
                }
            }
        }
        finally
        {
            ImGui.EndMenu();
        }
    }

    private void DrawIndividualMenu()
    {
        ImGui.TextUnformatted("Individual Pair Functions");
        var entryUID = _pair.UserData.AliasOrUID;

        if (_pair.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.None)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Folder, "Pair Groups", _menuWidth, true))
            {
                _selectTagForPairUi.Open(_pair);
            }
            UiSharedService.AttachToolTip("Choose pair groups for " + entryUID);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Unpair User", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                _ = _apiController.UserRemovePair(new(_pair.UserData));
            }
            UiSharedService.AttachToolTip("Hold CTRL and click to unpair from " + entryUID);
        }
        if (_pair.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.Bidirectional)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Send Pair Request", _menuWidth, true))
            {
                _ = _apiController.UserMakePairRequest(new(UserData: _pair.UserData));
            }
            UiSharedService.AttachToolTip("Send pair request to " + entryUID);
        }

        DrawAddToBlocklist(_menuWidth);

        if (!_pair.UserPair!.OwnPermissions.IsPaused())
        {
            var buttonHovered = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonHovered));
            var buttonActive = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonActive));

            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, buttonHovered);
            ImGui.PushStyleColor(ImGuiCol.HeaderActive, buttonActive);
            try
            {
                if (ImGui.BeginMenu("Pause Pair"))
                {
                    DrawPairPauseContent(_menuWidth);
                    ImGui.EndMenu();
                }
            }
            finally
            {
                ImGui.PopStyleColor(2);
            }
        }
        else
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Play, "Resume Pairing", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                var perm = _pair.UserPair!.OwnPermissions;
                perm.SetSticky(true);
                perm.SetPaused(paused: false);
                _ = _apiController.UserSetPairPermissions(new(_pair.UserData, perm));
            }
            UiSharedService.AttachToolTip("Hold CTRL and click to resume pairing with " + entryUID);
        }

        if (_pair.IndividualPairStatus == IndividualPairStatus.Bidirectional)
        {
            _addressBookCache ??= _ipcManager.Lifestream.GetAddressBookEntries();

            var buttonHovered = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonHovered));
            var buttonActive = ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.ButtonActive));

            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, buttonHovered);
            ImGui.PushStyleColor(ImGuiCol.HeaderActive, buttonActive);

            try
            {
                if (ImGui.BeginMenu("Lifestream Invite"))
                {
                    var folders = _ipcManager.Lifestream.GetAddressBookEntriesWithFolders();

                    // get default book first - "Default Book" is Lifestream's Default Address book. Anything outside of this will show up in a folder. And technically Default Book is already a folder. We are just handling it first. 
                    folders.TryGetValue("Default Book", out var defaultBookEntries);

                    if (defaultBookEntries != null)
                    {
                        var sortedRoot = defaultBookEntries
                            .OrderBy(e => string.IsNullOrWhiteSpace(e.Name) ? 1 : 0)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(e => e.World)
                            .ToList();

                        foreach (var entry in sortedRoot)
                        {
                            string addressName = _ipcManager.Lifestream
                                .GetAddressBookEntryTextWithName(entry);

                            if (ImGui.MenuItem($"{addressName}##ROOT_{entry.World}_{entry.City}_{entry.Ward}_{entry.Plot}_{entry.Apartment}_{entry.Name}"))
                            {
                                ImGui.CloseCurrentPopup();
                                _ = _apiController.SendLifestreamInviteToPair(_pair, entry);
                            }
                        }

                        if (sortedRoot.Count > 0)
                            ImGui.Separator();
                    }

                    // Folders
                    foreach (var folder in folders.OrderBy(f => f.Key))
                    {
                        if (folder.Key.Equals("Default Book", StringComparison.OrdinalIgnoreCase))
                            continue; //skip default book, already done. 

                        if (folder.Value.Count == 0)
                            continue; //if folder is empty doesnt render into the menu

                        if (ImGui.BeginMenu(folder.Key))
                        {
                            List<AddressBookEntry> sorted = folder.Value
                                .OrderBy(e => string.IsNullOrWhiteSpace(e.Name) ? 1 : 0)
                                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(e => e.World)
                                .ToList();

                            foreach (var entry in sorted)
                            {
                                string addressName = _ipcManager.Lifestream.GetAddressBookEntryTextWithName(entry);

                                if (ImGui.MenuItem($"{addressName}##{folder.Key}_{entry.World}_{entry.City}_{entry.Ward}_{entry.Plot}_{entry.Apartment}_{entry.Name}"))
                                {
                                    ImGui.CloseCurrentPopup();
                                    _ = _apiController.SendLifestreamInviteToPair(_pair, entry);
                                }
                            }

                            ImGui.EndMenu();
                        }
                    }

                    if (folders.Count > 1) // changed to 1 as Default Book is technically considered a folder, this removes double line draw.
                        ImGui.Separator();

                    if (ImGui.MenuItem("Use Current Location"))
                    {
                        ImGui.CloseCurrentPopup();
                        _ = _apiController.SendLifestreamInviteToPair(_pair);
                    }
                    ImGui.EndMenu();
                }
                UiSharedService.AttachToolTip("This will only notify the user if they have Lifestream installed.");
            }
            finally
            {
                ImGui.PopStyleColor(2);
            }
        }
    }

    private void DrawLeftSide()
    {
        string userPairText = string.Empty;

        ImGui.AlignTextToFramePadding();

        var permSticky = _pair.UserPair!.OwnPermissions.IsSticky();

        if (_pair.IsPaused && !permSticky)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow);
            _uiSharedService.IconText(FontAwesomeIcon.PauseCircle);
            userPairText = _pair.UserData.AliasOrUID + " is paused";
        }
        else if (_pair.IsPaused && permSticky)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            _uiSharedService.IconText(FontAwesomeIcon.FilterCircleXmark);
            userPairText = _pair.UserData.AliasOrUID + " is paused (sticky)";
        }
        else if (!_pair.IsOnline)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            _uiSharedService.IconText(_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided
                ? FontAwesomeIcon.ArrowsLeftRight
                : (_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional
                    ? FontAwesomeIcon.User : FontAwesomeIcon.Users));
            userPairText = _pair.UserData.AliasOrUID + " is offline";
        }
        else if (_pair.IsVisible)
        {
            _uiSharedService.IconText(FontAwesomeIcon.Eye, ImGuiColors.ParsedGreen);
            userPairText = _pair.UserData.AliasOrUID + " is visible: " + _pair.PlayerName + Environment.NewLine + "Click to target this player";
            if (ImGui.IsItemClicked())
            {
                var useFocusTarget = _configService.Current.UseFocusTarget;
                _mediator.Publish(new TargetPairMessage(_pair, useFocusTarget ? TargetType.FocusTarget : TargetType.Target));
            }
        }
        else
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen);
            _uiSharedService.IconText(_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional
                ? FontAwesomeIcon.User : FontAwesomeIcon.Users);
            userPairText = _pair.UserData.AliasOrUID + " is online";
        }

        if (_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided)
        {
            userPairText += UiSharedService.TooltipSeparator + "User has not added you back";
        }
        else if (_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional)
        {
            userPairText += UiSharedService.TooltipSeparator + "You are directly Paired";
        }

        if (_pair.LastAppliedDataBytes >= 0)
        {
            userPairText += UiSharedService.TooltipSeparator;
            userPairText += ((!_pair.IsPaired) ? "(Last) " : string.Empty) + "Mods Info" + Environment.NewLine;
            userPairText += "Files Size: " + UiSharedService.ByteToString(_pair.LastAppliedDataBytes, true);
            if (_pair.LastAppliedApproximateVRAMBytes >= 0)
            {
                userPairText += Environment.NewLine + "Approx. VRAM Usage: " + UiSharedService.ByteToString(_pair.LastAppliedApproximateVRAMBytes, true);
            }
            if (_pair.LastAppliedDataTris >= 0)
            {
                userPairText += Environment.NewLine + "Approx. Triangle Count (excl. Vanilla): "
                    + (_pair.LastAppliedDataTris > 1000 ? (_pair.LastAppliedDataTris / 1000d).ToString("0.0'k'") : _pair.LastAppliedDataTris);
            }
        }

        if (_syncedGroups.Any())
        {
            userPairText += UiSharedService.TooltipSeparator + string.Join(Environment.NewLine,
                _syncedGroups.Select(g =>
                {
                    var groupNote = _serverConfigurationManager.GetNoteForGid(g.GID);
                    var groupString = string.IsNullOrEmpty(groupNote) ? g.GroupAliasOrGID : $"{groupNote} ({g.GroupAliasOrGID})";
                    return "Paired through " + groupString;
                }));
        }

        UiSharedService.AttachToolTip(userPairText);

        if (_performanceConfigService.Current.ShowPerformanceIndicator
            && !_performanceConfigurationManager.HasOverride(PairOverrideList.AutoThresholdPausing, UserPair.User)
            && ((_performanceConfigService.Current.VRAMSizeWarningThresholdMiB > 0 && _performanceConfigService.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < _pair.LastAppliedApproximateVRAMBytes)
                || (_performanceConfigService.Current.TrisWarningThresholdThousands > 0 && _performanceConfigService.Current.TrisWarningThresholdThousands * 1000 < _pair.LastAppliedDataTris))
            && (!_pair.UserPair.OwnPermissions.IsSticky()
                || _performanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds))
        {
            ImGui.SameLine();

            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow);

            string userWarningText = "WARNING: This user exceeds one or more of your defined thresholds:" + UiSharedService.TooltipSeparator;
            bool shownVram = false;
            if (_performanceConfigService.Current.VRAMSizeWarningThresholdMiB > 0
                && _performanceConfigService.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < _pair.LastAppliedApproximateVRAMBytes)
            {
                shownVram = true;
                userWarningText += $"Approx. VRAM Usage: Used: {UiSharedService.ByteToString(_pair.LastAppliedApproximateVRAMBytes)}, Threshold: {_performanceConfigService.Current.VRAMSizeWarningThresholdMiB} MiB";
            }
            if (_performanceConfigService.Current.TrisWarningThresholdThousands > 0
                && _performanceConfigService.Current.TrisWarningThresholdThousands * 1000 < _pair.LastAppliedDataTris)
            {
                if (shownVram) userWarningText += Environment.NewLine;
                userWarningText += $"Approx. Triangle count: Used: {_pair.LastAppliedDataTris}, Threshold: {_performanceConfigService.Current.TrisWarningThresholdThousands * 1000}";
            }

            UiSharedService.AttachToolTip(userWarningText);
        }

        ImGui.SameLine();
    }

    private void DrawName(float leftSide, float rightSide)
    {
        _displayHandler.DrawPairText(_id, _pair, leftSide, () => rightSide - leftSide);
    }

    private void DrawPairedClientMenu()
    {
        DrawIndividualMenu();

        if (_syncedGroups.Any()) ImGui.Separator();
        foreach (var entry in _syncedGroups)
        {
            bool selfIsOwner = string.Equals(_apiController.UID, entry.Owner.UID, StringComparison.Ordinal);
            bool selfIsModerator = entry.GroupUserInfo.IsModerator();
            bool userIsModerator = entry.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var modinfo) && modinfo.IsModerator();
            bool userIsPinned = entry.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var info) && info.IsPinned();
            if (selfIsOwner || selfIsModerator)
            {
                var groupNote = _serverConfigurationManager.GetNoteForGid(entry.GID);
                var groupString = string.IsNullOrEmpty(groupNote) ? entry.GroupAliasOrGID : $"{groupNote} ({entry.GroupAliasOrGID})";

                if (ImGui.BeginMenu(groupString + " Moderation Functions"))
                {
                    DrawSyncshellMenu(entry, selfIsOwner, selfIsModerator, userIsPinned, userIsModerator);
                    ImGui.EndMenu();
                }
            }
        }
    }

    private float DrawRightSide()
    {
        var usingSingleClickPause = _configService.Current.NoPauseSubmenuForPairsOnMainUi;
        var pauseIcon = _pair.UserPair!.OwnPermissions.IsPaused() ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var pauseButtonSize = _uiSharedService.GetIconButtonSize(pauseIcon);
        var barButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisV);
        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        var windowEndX = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        float currentRightSide = windowEndX - barButtonSize.X;

        ImGui.SameLine(currentRightSide);
        ImGui.AlignTextToFramePadding();
        if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisV))
        {
            ImGui.OpenPopup("User Flyout Menu");
        }

        currentRightSide -= (pauseButtonSize.X + spacingX);
        ImGui.SameLine(currentRightSide);
        if (usingSingleClickPause)
        {
            if (_uiSharedService.IconButton(pauseIcon))
            {
                if (_pair.UserPair!.OwnPermissions.IsPaused())
                {
                    _mediator.Publish(new UnPauseMessage(_pair.UserData, false));
                }
                else
                {
                    _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Manual, PauseDuration.Indefinitely, SetSticky: UiSharedService.CtrlPressed()));
                }
            }
            UiSharedService.AttachToolTip(!_pair.UserPair!.OwnPermissions.IsPaused()
                ? ("Pause pairing with " + _pair.UserData.AliasOrUID
                    + (_pair.UserPair!.OwnPermissions.IsSticky()
                        ? string.Empty
                        : UiSharedService.TooltipSeparator + "Hold CTRL to enable preferred permissions while pausing." + Environment.NewLine + "This will leave this pair paused even if unpausing syncshells including this pair."))
                : "Resume pairing with " + _pair.UserData.AliasOrUID);
        }
        else
        {
            var pausePopupId = $"PausePopup##{_pair.UserData.UID}";
            if (_uiSharedService.IconButton(pauseIcon))
            {
                if (!_pair.IsPaused)
                {
                    ImGui.OpenPopup(pausePopupId);
                }
                else
                {
                    _mediator.Publish(new UnPauseMessage(_pair.UserData, false));
                }

            }
            UiSharedService.AttachToolTip(!_pair.UserPair!.OwnPermissions.IsPaused() ? ("Pause pairing with " + _pair.UserData.AliasOrUID) : "Resume pairing with " + _pair.UserData.AliasOrUID);
            if (ImGui.BeginPopup(pausePopupId))
            {
                using (ImRaii.PushId($"pausePopup-{_pair.UserData.UID}"))
                {
                    DrawPairPauseContent(_pauseMenuWidth, true);
                    ImGui.Separator();
                    DrawAddToBlocklist(_pauseMenuWidth);
                    if (_pauseMenuWidth <= 0)
                    {
                        _pauseMenuWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                    }
                }

                ImGui.EndPopup();
            }
        }
        if (_pair.IsPaired)
        {
            var individualSoundsDisabled = (_pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableSounds() ?? false);
            var individualAnimDisabled = (_pair.UserPair?.OwnPermissions.IsDisableAnimations() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableAnimations() ?? false);
            var individualVFXDisabled = (_pair.UserPair?.OwnPermissions.IsDisableVFX() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableVFX() ?? false);
            var individualIsSticky = _pair.UserPair!.OwnPermissions.IsSticky();
            var individualIcon = individualIsSticky ? FontAwesomeIcon.ArrowCircleUp : FontAwesomeIcon.InfoCircle;

            if (individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled || individualIsSticky)
            {
                currentRightSide -= (_uiSharedService.GetIconSize(individualIcon).X + spacingX);

                ImGui.SameLine(currentRightSide);
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled))
                    _uiSharedService.IconText(individualIcon);
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();

                    ImGui.TextUnformatted("Individual User permissions");
                    ImGui.Separator();

                    if (individualIsSticky)
                    {
                        _uiSharedService.IconText(individualIcon);
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("Preferred permissions enabled");
                        if (individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled)
                            ImGui.Separator();
                    }

                    if (individualSoundsDisabled)
                    {
                        var userSoundsText = "Sound sync";
                        _uiSharedService.IconText(FontAwesomeIcon.VolumeOff);
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted(userSoundsText);
                        ImGui.NewLine();
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("You");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableSounds());
                        ImGui.SameLine();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("They");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableSounds());
                    }

                    if (individualAnimDisabled)
                    {
                        var userAnimText = "Animation sync";
                        _uiSharedService.IconText(FontAwesomeIcon.Stop);
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted(userAnimText);
                        ImGui.NewLine();
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("You");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableAnimations());
                        ImGui.SameLine();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("They");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableAnimations());
                    }

                    if (individualVFXDisabled)
                    {
                        var userVFXText = "VFX sync";
                        _uiSharedService.IconText(FontAwesomeIcon.Circle);
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted(userVFXText);
                        ImGui.NewLine();
                        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("You");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableVFX());
                        ImGui.SameLine();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted("They");
                        _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableVFX());
                    }

                    ImGui.EndTooltip();
                }
            }
        }

        if (_charaDataManager.SharedWithYouData.TryGetValue(_pair.UserData, out var sharedData))
        {
            currentRightSide -= (_uiSharedService.GetIconSize(FontAwesomeIcon.Running).X + (spacingX / 2f));
            ImGui.SameLine(currentRightSide);
            _uiSharedService.IconText(FontAwesomeIcon.Running);
            UiSharedService.AttachToolTip($"This user has shared {sharedData.Count} Character Data Sets with you." + UiSharedService.TooltipSeparator
                + "Click to open the Character Data Hub and show the entries.");
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                _mediator.Publish(new OpenCharaDataHubWithFilterMessage(_pair.UserData));
            }
        }

        if (_currentGroup != null)
        {
            var icon = FontAwesomeIcon.None;
            var text = string.Empty;
            if (string.Equals(_currentGroup.OwnerUID, _pair.UserData.UID, StringComparison.Ordinal))
            {
                icon = FontAwesomeIcon.Crown;
                text = "User is owner of this syncshell";
            }
            else if (_currentGroup.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
            {
                if (userinfo.IsModerator())
                {
                    icon = FontAwesomeIcon.UserShield;
                    text = "User is moderator in this syncshell";
                }
                else if (userinfo.IsPinned())
                {
                    icon = FontAwesomeIcon.Thumbtack;
                    text = "User is pinned in this syncshell";
                }
                else if (userinfo.IsGuest())
                {
                    icon = FontAwesomeIcon.PersonWalkingLuggage;
                    text = "User is guest in this syncshell";
                }
            }

            if (!string.IsNullOrEmpty(text))
            {
                currentRightSide -= (_uiSharedService.GetIconSize(icon).X + spacingX);
                ImGui.SameLine(currentRightSide);
                _uiSharedService.IconText(icon);
                UiSharedService.AttachToolTip(text);
            }
        }

        if (((Pair.LastLoadedSoundSinceRedrawTime != null) || (Pair.LastLoadedVFXSinceRedrawTime != null)))
        {
            var individualSoundsDisabled = (_pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableSounds() ?? false);
            var individualAnimDisabled = (_pair.UserPair?.OwnPermissions.IsDisableAnimations() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableAnimations() ?? false);
            var individualVFXDisabled = (_pair.UserPair?.OwnPermissions.IsDisableVFX() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableVFX() ?? false);
            var individualIsSticky = _pair.UserPair!.OwnPermissions.IsSticky();
            var individualIcon = individualIsSticky ? FontAwesomeIcon.ArrowCircleUp : FontAwesomeIcon.InfoCircle;

            FontAwesomeIcon icon = FontAwesomeIcon.VolumeOff;
            FontAwesomeIcon icon2 = FontAwesomeIcon.WandMagicSparkles;
            float iconspacing = _uiSharedService.GetIconSize(individualIcon).X + spacingX;

            if (Pair.LastLoadedSoundSinceRedrawTime != null)
            {
                var timepassed = DateTimeOffset.UtcNow - Pair.LastLoadedSoundSinceRedrawTime.Value;
                var color = UiSharedService.TimePassedIconColor(timepassed, ImGuiColors.HealerGreen);
                if (timepassed.TotalMinutes <= TableHelper.decaylimit)
                {

                    currentRightSide -= iconspacing;

                    currentRightSide -= _uiSharedService.GetIconSize(icon).X + spacingX;
                    ImGui.SameLine(currentRightSide);
                    _uiSharedService.IconText(icon, color);


                    UiSharedService.AttachToolTip(
                        $"Started playing modded audio {UiSharedService.ApproxElapsedTimeToString(timepassed)}." +
                        $"{UiSharedService.TooltipSeparator}CTRL + Click to disable sound sync with {Pair.UserData.AliasOrUID}."
                    );

                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
                    {
                        var perm = _pair.UserPair!.OwnPermissions;

                        perm.SetSticky(true);
                        perm.SetDisableSounds(true);
                        _ = _apiController.UserSetPairPermissions(new(_pair.UserData, perm));
                    }
                }
            }


            if (Pair.LastLoadedVFXSinceRedrawTime != null)
            {
                var timepassed2 = DateTimeOffset.UtcNow - Pair.LastLoadedVFXSinceRedrawTime.Value;
                var color2 = UiSharedService.TimePassedIconColor(timepassed2, ImGuiColors.ParsedPink);
                if (timepassed2.TotalMinutes <= TableHelper.decaylimit)
                {
                    if (individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled || individualIsSticky)
                    {
                        currentRightSide += iconspacing;
                    }

                    if (Pair.LastLoadedSoundSinceRedrawTime != null)
                    {
                        currentRightSide -= _uiSharedService.GetIconSize(icon2).X + spacingX;
                    }
                    else
                    {
                        currentRightSide -= iconspacing * 3f;
                    }
                    ImGui.SameLine(currentRightSide);
                    _uiSharedService.IconText(icon2, color2);

                    UiSharedService.AttachToolTip(
                        $"Started playing modded VFX {UiSharedService.ApproxElapsedTimeToString(timepassed2)}." +
                        $"{UiSharedService.TooltipSeparator}CTRL + Click to disable VFX sync with {Pair.UserData.AliasOrUID}."
                    );

                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
                    {
                        var perm = _pair.UserPair!.OwnPermissions;

                        perm.SetSticky(true);
                        perm.SetDisableVFX(true);
                        _ = _apiController.UserSetPairPermissions(new(_pair.UserData, perm));
                    }
                }
            }
        }
        if (ImGui.BeginPopup("User Flyout Menu"))
            {
                using (ImRaii.PushId($"buttons-{_pair.UserData.UID}"))
                {
                    ImGui.TextUnformatted("Common Pair Functions");
                    DrawCommonClientMenu();
                    ImGui.Separator();
                    DrawPairedClientMenu();
                    if (_menuWidth <= 0)
                    {
                        _menuWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                    }
                }

                ImGui.EndPopup();
            }

            return currentRightSide - spacingX;
        }

    private void DrawSyncshellMenu(GroupFullInfoDto group, bool selfIsOwner, bool selfIsModerator, bool userIsPinned, bool userIsModerator)
    {
        if (selfIsOwner || ((selfIsModerator) && (!userIsModerator)))
        {
            ImGui.TextUnformatted("Syncshell Moderator Functions");
            var pinText = userIsPinned ? "Unpin user" : "Pin user";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Thumbtack, pinText, _menuWidth, true))
            {
                ImGui.CloseCurrentPopup();
                if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
                {
                    userinfo = API.Data.Enum.GroupPairUserInfo.IsPinned;
                }
                else
                {
                    userinfo.SetPinned(!userinfo.IsPinned());
                }
                _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userinfo));
            }
            UiSharedService.AttachToolTip("Pin this user to the Syncshell. Pinned users will not be deleted in case of a manually initiated Syncshell clean");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Remove user", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = _apiController.GroupRemoveUser(new(group.Group, _pair.UserData));
            }
            UiSharedService.AttachToolTip("Hold CTRL and click to remove user " + (_pair.UserData.AliasOrUID) + " from Syncshell");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserSlash, "Ban User", _menuWidth, true))
            {
                _mediator.Publish(new OpenBanUserPopupMessage(_pair, group));
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip("Ban user from this Syncshell");

            ImGui.Separator();
        }

        if (selfIsOwner)
        {
            ImGui.TextUnformatted("Syncshell Owner Functions");
            string modText = userIsModerator ? "Demod user" : "Mod user";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserShield, modText, _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
                {
                    userinfo = API.Data.Enum.GroupPairUserInfo.IsModerator;
                }
                else
                {
                    userinfo.SetModerator(!userinfo.IsModerator());
                }

                _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userinfo));
            }
            UiSharedService.AttachToolTip("Hold CTRL to change the moderator status for " + (_pair.UserData.AliasOrUID) + Environment.NewLine +
                "Moderators can kick, ban/unban, pin/unpin users and clear the Syncshell.");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Crown, "Transfer Ownership", _menuWidth, true) && UiSharedService.CtrlPressed() && UiSharedService.ShiftPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = _apiController.GroupChangeOwnership(new(group.Group, _pair.UserData));
            }
            UiSharedService.AttachToolTip("Hold CTRL and SHIFT and click to transfer ownership of this Syncshell to "
                + (_pair.UserData.AliasOrUID) + Environment.NewLine + "WARNING: This action is irreversible.");
        }
    }

    private void DrawPairPauseContent(float width, bool close = false)
    {
        const string keepPausedLabel = "Keep paused (set sticky)";
        width = Math.Max(width, _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Pause, keepPausedLabel));

        ImGui.TextUnformatted($"Pair {_pair.UserData.AliasOrUID}");
        ImGui.Separator();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, "Pause", width, true))
        {
            _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Manual, PauseDuration.Indefinitely));
            if (close) ImGui.CloseCurrentPopup();
        }
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, "Pause for 30 minutes", width, true))
        {
            _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Manual, PauseDuration.ThirtyMinutes));
            if (close) ImGui.CloseCurrentPopup();
        }
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, "Pause for 4 hours", width, true))
        {
            _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Manual, PauseDuration.FourHours));
            if (close) ImGui.CloseCurrentPopup();
        }
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, "Pause for 8 hours", width, true))
        {
            _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Manual, PauseDuration.EightHours));
            if (close) ImGui.CloseCurrentPopup();
        }
        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, keepPausedLabel, width, true))
            {
                _mediator.Publish(new PauseMessage(_pair.UserData, PauseReason.Permanent, PauseDuration.Indefinitely));
                if (close) ImGui.CloseCurrentPopup();
            }
        }
        UiSharedService.AttachToolTip("Hold CTRL and click to keep this user paused even when a shared syncshell is unpaused.");
    }

    private void DrawAddToBlocklist(float width)
    {
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Add to Blocklist", width, true))
        {
            _mediator.Publish(new OpenBlockUserPopupMessage(_pair.UserData));
            ImGui.CloseCurrentPopup();
        }
    }
}