using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using System.Numerics;

namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private UiNav.Tab<PrivacyAccessTabs>? _selectedTabPrivacyAccess;
    private IReadOnlyList<UiNav.Tab<PrivacyAccessTabs>>? _privacyAccessTabs;
    private IReadOnlyList<UiNav.Tab<PrivacyAccessTabs>> PrivacyAccessTabsList => _privacyAccessTabs ??=
    [
        new(PrivacyAccessTabs.AccountPreferences, "Account Preferences", DrawPrivacyAccessAccountPreferences),
        new(PrivacyAccessTabs.Permissions, "Permissions", DrawPrivacyAccessPermissions),
        new(PrivacyAccessTabs.PausedPairs, "Paused Pairs", DrawPausedPairs),
        new(PrivacyAccessTabs.BlockedPairs, "Blocked Pairs", DrawBlockedPairs),
        new(PrivacyAccessTabs.PluginAccess, "Plugin Access", DrawPluginAccess),
    ];

    private enum PrivacyAccessTabs
    {
        AccountPreferences,
        Permissions,
        PausedPairs,
        BlockedPairs,
        PluginAccess,
    }

    private string _uidToAddForIgnorePairRequest = string.Empty;
    private string? _selectedIgnoredUid;

    private string _uidToBlock = string.Empty;
    private string _pausedPairFilter = string.Empty;
    private string _blockedPairFilter = string.Empty;
    private (string Entry, Task<bool> Task)? _blockPairRequest;
    private Task<bool>? _unblockPairTask;

    private void DrawPrivacyAccessSettings()
    {
        _lastTab = "Privacy & Access";

        using var id = ImRaii.PushId("PrivacyAccess");
        _selectedTabPrivacyAccess = UiNav.DrawTabsUnderline(_theme, PrivacyAccessTabsList, _selectedTabPrivacyAccess, _uiShared.IconFont);

        using var child = ImRaii.Child("##panel", new Vector2(0, 0), false);

        _selectedTabPrivacyAccess.TabAction.Invoke();
    }

    private void DrawPrivacyAccessAccountPreferences()
    {
        _uiShared.BigText("Account Preferences");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("The options to allow pair requests and Lifestream invites apply to your entire PlayerSync account.");
        ImGuiHelpers.ScaledDummy(5f);

        if (!_apiController.IsConnected || _apiController.UserPreferences is not { } preferences)
        {
            UiSharedService.ColorTextWrapped("You must be connected to the service to change your account preferences.", ImGuiColors.DalamudYellow);

            return;
        }

        _uiShared.HeaderText("Pair Requests");
        UiSharedService.TextWrapped("You can still pair by entering a UID or vanity code when pair requests are disabled.");
        var allowPairRequests = preferences.IsEnablePairRequests;
        if (ImGui.Checkbox("Allow Pair Requests", ref allowPairRequests))
        {
            preferences.IsEnablePairRequests = allowPairRequests;
            _ = _apiController.UserUpdatePreferences(preferences);
        }
        _uiShared.DrawHelpText("Let other PlayerSync users send you direct pair requests.");

        var (uid, add) = _uiShared.DrawListEditorControls("Ignored UIDs", "You will not be notified of pair requests for ignored UIDs. UIDs are case sensitive.", "UID", 20, 
            ref _uidToAddForIgnorePairRequest, ref _selectedIgnoredUid);
        if (uid != null)
        {
            if (add)
            {
                _serverConfigurationManager.AddPairingRequestBlacklistUid(uid);
            }
            else
            {
                _serverConfigurationManager.RemovePairingRequestBlacklistUid(uid);
            }
        }

        var ignoredUids = _serverConfigurationManager.GetAllBlacklistUidForPairRequest();
        UiSharedService.DrawListEntries(ignoredUids.Select(value => (value, (string?)null)), ref _selectedIgnoredUid, copyOnClick: true);

        _uiShared.HeaderText("Other Plugins");
        var allowInvites = preferences.IsEnableLifestreamInvites;
        if (ImGui.Checkbox("Allow Lifestream Invites", ref allowInvites))
        {
            preferences.IsEnableLifestreamInvites = allowInvites;
            _ = _apiController.UserUpdatePreferences(preferences);
        }
        _uiShared.DrawHelpText("This setting has no meaningful effect if you don't have Lifestream installed.");

        using (ImRaii.PushIndent(2))
        using (ImRaii.Disabled(!allowInvites))
        {
            var lifestreamInvitesDirectPairsOnly = _configService.Current.LifestreamInvitesDirectPairsOnly;
            if (ImGui.Checkbox("Only allow invites from direct pairs", ref lifestreamInvitesDirectPairsOnly))
            {
                _configService.Current.LifestreamInvitesDirectPairsOnly = lifestreamInvitesDirectPairsOnly;
                _configService.Save();
            }
            _uiShared.DrawHelpText("Enabling this will only show Lifestream invites from users who are paired directly.");
        }
    }

    private void DrawPrivacyAccessPermissions()
    {
        _uiShared.BigText("Default Permission Settings");
        ImGuiHelpers.ScaledDummy(2);
        if (_apiController.IsConnected && _apiController.DefaultPermissions is { } perms)
        {
            UiSharedService.TextWrapped("Note: The default permissions settings here are not applied retroactively to existing pairs or joined Syncshells.");
            UiSharedService.TextWrapped("Note: The default permissions settings here are sent and stored on the connected service.");
            ImGuiHelpers.ScaledDummy(5f);
            bool individualIsSticky = perms.IndividualIsSticky;
            bool disableIndividualSounds = perms.DisableIndividualSounds;
            bool disableIndividualAnimations = perms.DisableIndividualAnimations;
            bool disableIndividualVFX = perms.DisableIndividualVFX;
            if (ImGui.Checkbox("Individually set permissions become preferred permissions", ref individualIsSticky))
            {
                perms.IndividualIsSticky = individualIsSticky;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("The preferred attribute means that the permissions to that user will never change through any of your permission changes to Syncshells " +
                "(i.e. if you have paused one specific user in a Syncshell and they become preferred permissions, then pause and unpause the same Syncshell, the user will remain paused - " +
                "if a user does not have preferred permissions, it will follow the permissions of the Syncshell and be unpaused)." + Environment.NewLine + Environment.NewLine +
                "This setting means:" + Environment.NewLine +
                "  - All new individual pairs get their permissions defaulted to preferred permissions." + Environment.NewLine +
                "  - All individually set permissions for any pair will also automatically become preferred permissions. This includes pairs in Syncshells." + Environment.NewLine + Environment.NewLine +
                "It is possible to remove or set the preferred permission state for any pair at any time." + Environment.NewLine + Environment.NewLine +
                "If unsure, leave this setting off.");
            ImGuiHelpers.ScaledDummy(3f);

            if (ImGui.Checkbox("Disable individual pair sounds", ref disableIndividualSounds))
            {
                perms.DisableIndividualSounds = disableIndividualSounds;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable sound sync for all new individual pairs.");
            if (ImGui.Checkbox("Disable individual pair animations", ref disableIndividualAnimations))
            {
                perms.DisableIndividualAnimations = disableIndividualAnimations;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable animation sync for all new individual pairs.");
            if (ImGui.Checkbox("Disable individual pair VFX", ref disableIndividualVFX))
            {
                perms.DisableIndividualVFX = disableIndividualVFX;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable VFX sync for all new individual pairs.");
            ImGuiHelpers.ScaledDummy(5f);
            bool disableGroundSounds = perms.DisableGroupSounds;
            bool disableGroupAnimations = perms.DisableGroupAnimations;
            bool disableGroupVFX = perms.DisableGroupVFX;
            if (ImGui.Checkbox("Disable Syncshell pair sounds", ref disableGroundSounds))
            {
                perms.DisableGroupSounds = disableGroundSounds;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable sound sync for all non-sticky pairs in newly joined syncshells.");
            if (ImGui.Checkbox("Disable Syncshell pair animations", ref disableGroupAnimations))
            {
                perms.DisableGroupAnimations = disableGroupAnimations;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable animation sync for all non-sticky pairs in newly joined syncshells.");
            if (ImGui.Checkbox("Disable Syncshell pair VFX", ref disableGroupVFX))
            {
                perms.DisableGroupVFX = disableGroupVFX;
                _ = _apiController.UserUpdateDefaultPermissions(perms);
            }
            _uiShared.DrawHelpText("This setting will disable VFX sync for all non-sticky pairs in newly joined syncshells.");
        }
        else
        {
            UiSharedService.ColorTextWrapped("Default Permission Settings unavailable for this service. " +
                "You need to connect to this service to change the default permissions since they are stored on the service.", ImGuiColors.DalamudYellow);
        }
    }

    private void DrawPausedPairs()
    {
        using var id = ImRaii.PushId("pausedPairs");
        _uiShared.BigText("Paused Pairs");
        ImGuiHelpers.ScaledDummy(2f);

        UiSharedService.TextWrapped("This shows all pairs you have paused, not just players around you.");
        UiSharedService.TextWrapped("Players may be paused manually, or automatically from exceeding performance thresholds.");
        ImGuiHelpers.ScaledDummy(5f);

        var selectedReason = _uiShared.DrawPausedPairFilters("privacyAccessPausedReasonFilter", ref _pausedPairFilter);
        ImGuiHelpers.ScaledDummy(2f);

        var available = ImGui.GetContentRegionAvail();
        var tableWidth = MathF.Max(1f, available.X - UiScale.ScaledFloat(8f));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, UiScale.ScaledVector(8f, 4f));
        using var table = ImRaii.Table("pauseTable", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg, new Vector2(tableWidth, available.Y));
        if (!table)
        {
            return;
        }

        var actionsWidth = MathF.Max(ImGuiHelpers.GetButtonSize("Unpause").X, ImGuiHelpers.GetButtonSize("Unblock").X);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("WWWWWWWWWW").X);
        ImGui.TableSetupColumn("Alias", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, actionsWidth);
        ImGui.TableHeadersRow();

        var filter = _pausedPairFilter.Trim();
        foreach (var pair in _pairManager.PairsWithGroups.Keys.Where(pair => pair.IsPaused))
        {
            var pauseReason = pair.GetPauseReason();
            if (selectedReason != null && !string.Equals(pauseReason, selectedReason, StringComparison.Ordinal))
            {
                continue;
            }

            var user = pair.UserData;
            var alias = user.Alias ?? string.Empty;
            var pauseNote = pair.UserPair?.OwnPermissions.IsPaused() == true ? _serverConfigurationManager.GetPauseNoteForUid(user.UID) : null;
            var reason = string.IsNullOrWhiteSpace(pauseNote) ? pauseReason : pauseNote;
            if (filter.Length > 0 && !user.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !alias.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !reason.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (usePairColor, pairColor) = _uiShared.GetPairNameColorForUiList(pair);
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
            UiSharedService.AttachToolTip("Click to copy");

            // Alias
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            using (ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor))
            {
                UiSharedService.TextWrapped(alias);
            }
            var rowEndY = ImGui.GetCursorPosY();

            // Reason
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            UiSharedService.TextWrapped(reason);
            rowEndY = MathF.Max(rowEndY, ImGui.GetCursorPosY());

            // Actions
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (ImGui.Button($"Unpause##{user.UID}"))
            {
                Mediator.Publish(new UnPauseMessage(user, false));
            }

            // Row highlighting
            if (TableHelper.SRowhovered(rowStartY, MathF.Max(rowEndY, ImGui.GetCursorPosY())))
            {
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            }
        }
    }

    private void DrawBlockedPairs()
    {
        if (_blockPairRequest is { } request && request.Task.IsCompleted)
        {
            if (request.Task.IsCompletedSuccessfully && request.Task.Result && string.Equals(_uidToBlock, request.Entry, StringComparison.Ordinal))
            {
                _uidToBlock = string.Empty;
            }

            _blockPairRequest = null;
        }

        _uiShared.BigText("Blocked Pairs");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("When you block a UID, all forms of pairing will be prevented.");
        ImGuiHelpers.ScaledDummy(5f);

        if (!_apiController.IsConnected)
        {
            UiSharedService.ColorTextWrapped("You must be connected to the service to manage blocked pairs.", ImGuiColors.DalamudYellow);

            return;
        }

        _uiShared.HeaderText("Block UID from pairing");
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##blockUid", "UID", ref _uidToBlock, 11);
        ImGui.SameLine();

        var uid = _uidToBlock.Trim();
        var isUnblocking = _unblockPairTask is { IsCompleted: false };
        using (ImRaii.Disabled(uid.Length is 0 or > 10 || uid == _apiController.UID || isUnblocking || _blockPairRequest != null))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Ban, "Block"))
            {
                var entry = _uidToBlock;
                Mediator.Publish(new OpenBlockUserPopupMessage(new UserData(uid), task => _blockPairRequest = (entry, task)));
            }
        }

        ImGuiHelpers.ScaledDummy(2f);
        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        ImGui.InputText("Filter##blockedPairs", ref _blockedPairFilter, 128);
        ImGuiHelpers.ScaledDummy(2f);

        var (blockedPairs, isUnavailable) = _apiController.BlockedPairs;
        if (blockedPairs == null)
        {
            if (isUnavailable)
            {
                UiSharedService.ColorTextWrapped("Could not load blocked pairs from this service.", ImGuiColors.DalamudYellow);
            }
            else
            {
                ImGui.TextUnformatted("Loading blocked pairs...");
            }

            return;
        }

        if (blockedPairs.Count == 0)
        {
            ImGui.TextUnformatted("No blocked pairs.");

            return;
        }

        var available = ImGui.GetContentRegionAvail();
        var tableWidth = MathF.Max(1f, available.X - UiScale.ScaledFloat(8f));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, UiScale.ScaledVector(8f, 4f));
        using var table = ImRaii.Table("blockedPairs", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg, new Vector2(tableWidth, available.Y));
        if (!table)
        {
            return;
        }

        var actionsWidth = MathF.Max(ImGuiHelpers.GetButtonSize("Unpause").X, ImGuiHelpers.GetButtonSize("Unblock").X);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("WWWWWWWWWW").X);
        ImGui.TableSetupColumn("Alias", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, actionsWidth);
        ImGui.TableHeadersRow();

        var filter = _blockedPairFilter.Trim();
        var hasMatches = false;
        foreach (var blockedPair in blockedPairs)
        {
            var user = blockedPair.User;
            var alias = user.Alias ?? string.Empty;
            if (filter.Length > 0 && !user.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !alias.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !(blockedPair.Reason?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            hasMatches = true;
            using var id = ImRaii.PushId(user.UID);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var rowStartY = ImGui.GetCursorPosY();

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(user.UID);
            UiSharedService.CopyUidOnClick(user.UID);
            UiSharedService.AttachToolTip("Click to copy");

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            UiSharedService.TextWrapped(alias);
            var rowEndY = ImGui.GetCursorPosY();

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            UiSharedService.TextWrapped(blockedPair.Reason ?? string.Empty);
            rowEndY = MathF.Max(rowEndY, ImGui.GetCursorPosY());

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            using (ImRaii.Disabled(isUnblocking))
            {
                if (ImGui.Button("Unblock"))
                {
                    _unblockPairTask = _apiController.UserBlockPair(new(user, IsBlocked: false));
                }
            }

            if (TableHelper.SRowhovered(rowStartY, MathF.Max(rowEndY, ImGui.GetCursorPosY())))
            {
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            }
        }

        if (!hasMatches)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(2);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("No matching blocked pairs.");
        }
    }

    private void DrawPluginAccess()
    {
        _lastTab = "Plugin Access";

        var tableWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X - UiScale.ScaledFloat(8f));
        using var table = ImRaii.Table("##PluginAccess", 3, ImGuiTableFlags.SizingStretchProp, new Vector2(tableWidth, 0f));

        ImGui.TableSetupColumn("Plugin Name");
        ImGui.TableSetupColumn("Internal Name");
        ImGui.TableSetupColumn("Direct Pair Access", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();

        foreach (var plugin in _genericPluginProvider.GetPluginAccess())
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(plugin.DisplayName);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(plugin.InternalName);
            ImGui.TableNextColumn();

            if (plugin.HasDirectPairAccess)
            {
                using var id = ImRaii.PushId(plugin.InternalName);
                if (_uiShared.IconTextButton(FontAwesomeIcon.Times, "Revoke Access"))
                {
                    _genericPluginProvider.RevokeOnlineDirectPairAccess(plugin.InternalName);
                }
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Access not granted");
            }
        }
    }
}
