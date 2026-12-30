using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.WebAPI;

namespace MareSynchronos.UI.Handlers;

public class IdDisplayHandler
{
    private readonly MareConfigService _mareConfigService;
    private readonly MareMediator _mediator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly Dictionary<string, bool> _showIdForEntry = new(StringComparer.Ordinal);
    private string _editComment = string.Empty;
    private string _editEntry = string.Empty;
    private bool _editIsUid = false;
    private string _lastMouseOverUid = string.Empty;
    private bool _popupShown = false;
    private DateTime? _popupTime;
    private readonly UiSharedService _uiSharedService;

    public IdDisplayHandler(MareMediator mediator, UiSharedService uiShared, ServerConfigurationManager serverManager, MareConfigService mareConfigService)
    {
        _uiSharedService = uiShared;
        _mediator = mediator;
        _serverManager = serverManager;
        _mareConfigService = mareConfigService;
    }

    public void DrawGroupText(string id, GroupFullInfoDto group, float textPosX, Func<float> editBoxWidth)
    {
        ImGui.SameLine(textPosX);
        (bool textIsUid, string playerText) = GetGroupText(group);
        if (!string.Equals(_editEntry, group.GID, StringComparison.Ordinal))
        {
            ImGui.AlignTextToFramePadding();

            using (ImRaii.PushFont(UiBuilder.MonoFont, textIsUid))
                ImGui.TextUnformatted(playerText);

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = textIsUid;
                if (_showIdForEntry.ContainsKey(group.GID))
                {
                    prevState = _showIdForEntry[group.GID];
                }
                _showIdForEntry[group.GID] = !prevState;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (_editIsUid)
                {
                    _serverManager.SetNoteForUid(_editEntry, _editComment, save: true);
                }
                else
                {
                    _serverManager.SetNoteForGid(_editEntry, _editComment, save: true);
                }
                _mediator.Publish(new RefreshUiMessage());

                _editComment = _serverManager.GetNoteForGid(group.GID) ?? string.Empty;
                _editEntry = group.GID;
                _editIsUid = false;
            }
        }
        else
        {
            ImGui.AlignTextToFramePadding();

            ImGui.SetNextItemWidth(editBoxWidth.Invoke());
            if (ImGui.InputTextWithHint("", "Name/Notes", ref _editComment, 255, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                _serverManager.SetNoteForGid(group.GID, _editComment, save: true);
                _mediator.Publish(new RefreshUiMessage());
                _editEntry = string.Empty;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editEntry = string.Empty;
            }
            UiSharedService.AttachToolTip("Hit ENTER to save\nRight click to cancel");
        }
    }

    public void DrawPairText(string id, Pair pair, float textPosX, float availableWidth, bool rgbName = false)
    {
        if (availableWidth <= 0)
        {
            return;
        }

        bool showProfileIcon = _mareConfigService.Current.ShowProfileIconByNames && pair.HasProfile && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused() && (!pair.IsOneSidedPair || pair.UserPair.Groups.Any());
        if (showProfileIcon)
        {
            float profileWidth = _uiSharedService.GetIconSize(FontAwesomeIcon.Portrait).X + ImGui.GetStyle().ItemSpacing.X;
            showProfileIcon = availableWidth > profileWidth;
            if (showProfileIcon)
            {
                availableWidth -= profileWidth;
            }
        }

        ImGui.SameLine(textPosX);
        ImGui.AlignTextToFramePadding();
        if (!string.Equals(_editEntry, pair.UserData.UID, StringComparison.Ordinal))
        {
            var (textIsUid, playerText) = GetPlayerText(pair);

            var filterReasons = pair.AppearanceFilterReasons;
            bool isAppearanceFiltered = filterReasons != CharacterDataFilterReason.None;
            bool waitingForData = pair.IsVisible && !pair.HasCachedData;
            var (usePairColor, pairColor) = waitingForData ? (true, ImGui.GetColorU32(ImGuiColors.DalamudGrey)) 
                : rgbName ? (true, ImGui.GetColorU32(UiSharedService.ColorRGBWave())) 
                : _uiSharedService.GetPairNameColorForUiList(pair, filterReasons);

            bool truncated;
            using (ImRaii.PushFont(UiBuilder.MonoFont, textIsUid))
            using (ImRaii.PushColor(ImGuiCol.Text, pairColor, usePairColor))
            {
                var textSize = ImGui.CalcTextSize(playerText);
                truncated = textSize.X > availableWidth;
                if (truncated)
                {
                    // hover and click to the same width as the shortened text
                    ImGui.Dummy(new(availableWidth, ImGui.GetFrameHeight()));
                    var start = ImGui.GetItemRectMin();
                    start.Y += ImGui.GetStyle().FramePadding.Y;
                    var end = ImGui.GetItemRectMax();
                    ImGuiP.RenderTextEllipsis(ImGui.GetWindowDrawList(), start, end, end.X, end.X, playerText, textSize);
                }
                else
                {
                    ImGui.TextUnformatted(playerText);
                }
            }

            if (ImGui.IsItemHovered())
            {
                if (!string.Equals(_lastMouseOverUid, id))
                {
                    _popupTime = DateTime.UtcNow.AddSeconds(_mareConfigService.Current.ProfileDelay);
                }

                _lastMouseOverUid = id;

                bool showProfile = _mareConfigService.Current.ProfilesShow && _popupTime < DateTime.UtcNow;
                if (waitingForData)
                {
                    UiSharedService.AttachToolTip("No pair data received yet", truncated ? playerText : null);
                }
                else if (isAppearanceFiltered)
                {
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons, truncated ? playerText : null);
                }
                else if (!showProfile)
                {
                    var actions = "Left click to switch between UID display and nick" + Environment.NewLine + "Right click to change nick for " + pair.UserData.AliasOrUID
                        + Environment.NewLine + "Middle Mouse Button to open their profile in a separate window";
                    UiSharedService.AttachPairNameToolTip(pair, filterReasons, truncated ? playerText + UiSharedService.TooltipSeparator + actions : actions);
                }
                else if (truncated)
                {
                    UiSharedService.AttachToolTip(playerText);
                }

                if (showProfile && !_popupShown)
                {
                    _popupShown = true;
                    _mediator.Publish(new ProfilePopoutToggle(pair));
                }
            }
            else
            {
                if (string.Equals(_lastMouseOverUid, id))
                {
                    _mediator.Publish(new ProfilePopoutToggle(Pair: null));
                    _lastMouseOverUid = string.Empty;
                    _popupShown = false;
                }
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = textIsUid;
                if (_showIdForEntry.ContainsKey(pair.UserData.UID))
                {
                    prevState = _showIdForEntry[pair.UserData.UID];
                }
                _showIdForEntry[pair.UserData.UID] = !prevState;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (_editIsUid)
                {
                    _serverManager.SetNoteForUid(_editEntry, _editComment, save: true);
                }
                else
                {
                    _serverManager.SetNoteForGid(_editEntry, _editComment, save: true);
                }
                _mediator.Publish(new RefreshUiMessage());

                _editComment = pair.GetNote() ?? string.Empty;
                _editEntry = pair.UserData.UID;
                _editIsUid = true;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Middle))
            {
                _mediator.Publish(new ProfileOpenStandaloneMessage(pair));
            }
        }
        else
        {
            ImGui.SetNextItemWidth(availableWidth);
            if (ImGui.InputTextWithHint("##" + pair.UserData.UID, "Nick/Notes", ref _editComment, 255, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                _serverManager.SetNoteForUid(pair.UserData.UID, _editComment);
                _serverManager.SaveNotes();
                _mediator.Publish(new RefreshUiMessage());
                _editEntry = string.Empty;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editEntry = string.Empty;
            }
            UiSharedService.AttachToolTip("Hit ENTER to save\nRight click to cancel");
        }

        if (!showProfileIcon)
        {
            return;
        }

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();

        _uiSharedService.IconText(FontAwesomeIcon.Portrait);

        UiSharedService.AttachToolTip("Open Profile");

        if (ImGui.IsItemHovered())
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        if (ImGui.IsItemClicked())
            _mediator.Publish(new ProfileOpenStandaloneMessage(pair));
    }

    public (bool isGid, string text) GetGroupText(GroupFullInfoDto group)
    {
        if (group.PublicData.IsZoneSync)
        {
            return (true, "Zone Syncshell"!);
        }
        var textIsGid = true;
        bool showUidInsteadOfName = ShowGidInsteadOfName(group);
        string? groupText = _serverManager.GetNoteForGid(group.GID);
        if (!showUidInsteadOfName && groupText != null)
        {
            if (string.IsNullOrEmpty(groupText))
            {
                groupText = group.GroupAliasOrGID;
            }
            else
            {
                textIsGid = false;
            }
        }
        else
        {
            groupText = group.GroupAliasOrGID;
        }

        return (textIsGid, groupText!);
    }

    public (bool isUid, string text) GetPlayerText(Pair pair)
    {
        var textIsUid = true;
        bool showUidInsteadOfName = ShowUidInsteadOfName(pair);
        string? playerText = _serverManager.GetNoteForUid(pair.UserData.UID);
        if (!showUidInsteadOfName && playerText != null)
        {
            if (string.IsNullOrEmpty(playerText))
            {
                playerText = pair.UserData.AliasOrUID;
            }
            else
            {
                textIsUid = false;
            }
        }
        else
        {
            playerText = pair.UserData.AliasOrUID;
        }

        if (_mareConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible && pair.IsVisible && !showUidInsteadOfName)
        {
            playerText = pair.PlayerName;
            textIsUid = false;
            if (_mareConfigService.Current.PreferNotesOverNamesForVisible)
            {
                var note = pair.GetNote();
                if (note != null)
                {
                    playerText = note;
                }
            }
        }

        return (textIsUid, playerText!);
    }

    public string GetUserAlias(string uid, ApiController apiController, PairManager pairManager)
    {
        if (uid == apiController.UID)
        {
            return apiController.DisplayName;
        }
        else
        {
            var ownerPair = pairManager.GetPairByUID(uid);
            if (ownerPair != null)
            {
                return ownerPair.UserData.AliasOrUID;
            }
            else
            {
                return uid;
            }
        }
    }

    public string GetGroupAlias(string gid, PairManager pairManager)
    {
        var group = pairManager.Groups.FirstOrDefault(pair => pair.Key.GID == gid).Value;
        if (group != null)
        {
            return group.GroupAliasOrGID;
        }
        else
        {
            return gid;
        }
    }

    public void Clear()
    {
        _editEntry = string.Empty;
        _editComment = string.Empty;
    }

    public void OpenProfile(Pair entry)
    {
        _mediator.Publish(new ProfileOpenStandaloneMessage(entry));
    }

    private bool ShowGidInsteadOfName(GroupFullInfoDto group)
    {
        _showIdForEntry.TryGetValue(group.GID, out var showidInsteadOfName);

        return showidInsteadOfName;
    }

    private bool ShowUidInsteadOfName(Pair pair)
    {
        _showIdForEntry.TryGetValue(pair.UserData.UID, out var showidInsteadOfName);

        return showidInsteadOfName;
    }
}
