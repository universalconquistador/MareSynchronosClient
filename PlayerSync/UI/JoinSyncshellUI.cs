using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.UI;

internal class JoinSyncshellUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private string _desiredSyncshellToJoin = string.Empty;
    private string? _prefillSyncshellToJoin = null;
    private GroupJoinInfoDto? _groupJoinInfo = null;
    private PreloadJoinSyncshellDtoMessage? _groupJoinInvite;
    private GroupJoinResult? _initialJoinResult;
    private Task<GroupJoinResult>? _groupJoinFinalizeTask;
    private DefaultPermissionsDto _ownPermissions = null!;
    private string _previousPassword = string.Empty;
    private string _syncshellPassword = string.Empty;
    private bool _desiredPasswordless = false;
    private bool _passwordless = false;
    private bool _isGuestModeEnabled = false;
    private bool _guestmode = false;
    private int _globalControlCountdown = 0;
    private bool _timerRunning = false;
    private readonly UiTheme _theme;

    public JoinSyncshellUI(ILogger<JoinSyncshellUI> logger, MareMediator mediator,
        UiSharedService uiSharedService, ApiController apiController, PerformanceCollectorService performanceCollectorService, UiTheme theme)
        : base(logger, mediator, "Join existing Syncshell###PlayerSyncJoinSyncshell", performanceCollectorService)
    {
        _uiSharedService = uiSharedService;
        _apiController = apiController;
        _theme = theme;
        SizeConstraints = new()
        {
            MinimumSize = new(700, 405),
            MaximumSize = new(700, 405)
        };

        Mediator.Subscribe<DisconnectedMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<PrefillJoinSyncshellParameters>(this, message =>
        {
            _prefillSyncshellToJoin = message.GroupId;
            _desiredPasswordless = message.ExpectPasswordless;
            _isGuestModeEnabled = message.IsGuestModeEnabled;
        });
        Mediator.Subscribe<PreloadJoinSyncshellDtoMessage>(this, message =>
        {
            _groupJoinInvite = message;
            IsOpen = true;
        });
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize;
    }

    private async Task GlobalControlCountdown(int countdown)
    {
        if (_timerRunning) return;
        _timerRunning = true;
        _globalControlCountdown = countdown;
        while (_globalControlCountdown > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _globalControlCountdown--;
        }
    }

    public override void OnOpen()
    {
        _desiredSyncshellToJoin = _prefillSyncshellToJoin ?? string.Empty;
        _prefillSyncshellToJoin = null;
        _passwordless = _desiredPasswordless;
        _guestmode = _isGuestModeEnabled;
        _desiredPasswordless = false;
        _isGuestModeEnabled = false;
        _syncshellPassword = string.Empty;
        _previousPassword = string.Empty;
        _groupJoinInfo = null;
        _initialJoinResult = null;
        _ownPermissions = _apiController.DefaultPermissions.DeepClone()!;
    }

    public override void OnClose()
    {
        _groupJoinFinalizeTask = null;
        base.OnClose();
    }

    private async Task<GroupJoinResult> FinalizeJoinAsync(GroupJoinDto dto)
    {
        try
        {
            return await _apiController.GroupJoinFinalizeV2(dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to finalize Syncshell join");
            return GroupJoinResult.Unknown;
        }
    }

    protected override void DrawInternal()
    {
        using var theme = _theme.PushWindowStyle();

        if (Interlocked.Exchange(ref _groupJoinInvite, null) is { } invite)
        {
            _initialJoinResult = invite.Result;
            _groupJoinInfo = invite.Dto;
            _previousPassword = invite.Password;
            _groupJoinFinalizeTask = null;
        }

        GroupJoinResult? joinResult = _groupJoinFinalizeTask is { IsCompletedSuccessfully: true } joinTask
            ? joinTask.Result
            : null;
        if (joinResult == GroupJoinResult.Success)
        {
            IsOpen = false;
            return;
        }

        using (_uiSharedService.UidFont.Push())
            //ImGui.TextUnformatted(_groupJoinInfo == null || !_groupJoinInfo.Success ? "Join Syncshell" : "Finalize join Syncshell " + _groupJoinInfo.GroupAliasOrGID);
            if (_groupJoinInfo == null || !_groupJoinInfo.Success)
            {
                ImGui.TextUnformatted("Join Syncshell");
                //ImGui.Separator();
            }

        if (_groupJoinInfo == null || !_groupJoinInfo.Success)
        {
            float PositionalX = 142f * ImGui.GetIO().FontGlobalScale;  // Fixed position reference for the text boxes
            float inputboxsize = 250f;
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.TextWrapped("You may join up to " + _apiController.ServerInfo.MaxGroupsJoinedByUser + " Syncshells on this server." + Environment.NewLine + Environment.NewLine +
                "Joining a Syncshell will pair you implicitly with all existing users in the Syncshell." + Environment.NewLine + Environment.NewLine +
                "All permissions to all users in the Syncshell will be set to the preferred Syncshell permissions on joining, excluding prior set preferred permissions.");
            UiSharedService.ColorTextWrapped("You can find the default permission under Settings -> Service -> Permissions", ImGuiColors.DalamudYellow);
            ImGuiHelpers.ScaledDummy(2f);
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(2f);
            ImGui.TextUnformatted("Note: Syncshell ID and Password are case sensitive. MSS- is part of Syncshell IDs, unless using Vanity IDs.");

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Syncshell ID");
            ImGui.SameLine();  
            ImGui.SetCursorPosX(PositionalX);
            ImGui.SetNextItemWidth(inputboxsize * ImGui.GetIO().FontGlobalScale);
            ImGui.InputTextWithHint("##syncshellId", "Full Syncshell ID", ref _desiredSyncshellToJoin, 20);

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Syncshell Password");
            ImGui.SameLine();
            ImGui.SetCursorPosX(PositionalX);
            if (_passwordless || _guestmode)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                {
                    if (_guestmode)
                    {
                        ImGui.TextUnformatted("(None) - You will join as a guest user.");
                    }
                    else
                    {
                        ImGui.TextUnformatted("(None)");
                    }
                }
            }
            else
            {
                ImGui.SetNextItemWidth(inputboxsize * ImGui.GetIO().FontGlobalScale);
                ImGui.InputTextWithHint("##syncshellpw", "Password", ref _syncshellPassword, 50, ImGuiInputTextFlags.Password);
            }
            ImGuiHelpers.ScaledDummy(2f);
            var syncshellToJoin = _desiredSyncshellToJoin.Trim();
            using (ImRaii.Disabled(string.IsNullOrEmpty(syncshellToJoin)))
            {
                var icon = Dalamud.Interface.FontAwesomeIcon.Plus;
                var iconButtonSize = _uiSharedService.GetIconTextButtonSize(icon, "Join Syncshell");
                ImGui.SetCursorPosX(PositionalX + inputboxsize * ImGui.GetIO().FontGlobalScale - iconButtonSize);
                if (_uiSharedService.IconTextButton(icon, "Join Syncshell"))
                {
                    try
                    {
                        (_initialJoinResult, _groupJoinInfo) = _apiController.GroupJoinV2(
                            new GroupPasswordDto(new API.Data.GroupData(syncshellToJoin), _syncshellPassword)).GetAwaiter().GetResult();
                        _previousPassword = _syncshellPassword;
                        _syncshellPassword = string.Empty;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to check Syncshell join");
                        _initialJoinResult = GroupJoinResult.Unknown;
                    }
                }
            }
            if (_initialJoinResult is { } failure && failure != GroupJoinResult.Success)
            {
                var message = failure == GroupJoinResult.Unknown
                    ? "Failed to join the Syncshell. This is due to one of following reasons:" + Environment.NewLine +
                        "- The Syncshell does not exist or the password is incorrect" + Environment.NewLine +
                        "- You are already in that Syncshell or are banned from that Syncshell" + Environment.NewLine +
                        "- The Syncshell is at capacity or has invites disabled" + Environment.NewLine
                    : GetJoinFailureMessage(failure);
                UiSharedService.ColorTextWrapped(message, ImGuiColors.DalamudYellow);
            }
        }
        else
        {
            //ImGui.TextUnformatted("You are about to join the Syncshell " + _groupJoinInfo.GroupAliasOrGID + " by " + _groupJoinInfo.OwnerAliasOrUID);
            _uiSharedService.HeaderText("Joining Syncshell: " + _groupJoinInfo.GroupAliasOrGID);
            ImGuiHelpers.ScaledDummy(2f);
            _uiSharedService.HeaderText("Syncshell Owner: " + _groupJoinInfo.OwnerAliasOrUID);
            UiSharedService.CopyUidOnClick(_groupJoinInfo.Owner.UID);
            ImGuiHelpers.ScaledDummy(2f);
            ImGui.Separator();

            bool sep = false;
            if (!string.IsNullOrEmpty(_groupJoinInfo.PublicData.GroupProfile?.Description ?? ""))
            {
                ImGuiHelpers.ScaledDummy(2f);
                //ImGui.TextColored(ImGuiColors.DalamudGrey, "Syncshell Profile");
                _uiSharedService.HeaderText("Syncshell Description");
                ImGui.TextWrapped(_groupJoinInfo.PublicData.GroupProfile!.Description);
                sep = true;
            }

            if (!string.IsNullOrEmpty(_groupJoinInfo.PublicData.GroupProfile?.Rules ?? ""))
            {
                ImGuiHelpers.ScaledDummy(2f);
                //ImGui.TextColored(ImGuiColors.DalamudRed, "This Syncshell has the following rules:");
                _uiSharedService.HeaderText("This Syncshell has the following rules:", ImGuiColors.DalamudRed);
                ImGui.TextWrapped(_groupJoinInfo.PublicData.GroupProfile!.Rules);
                sep = true;

                _ = GlobalControlCountdown(5);
            }
            if (sep)
            {
                ImGuiHelpers.ScaledDummy(2f);
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(2f);
            }
            
            _uiSharedService.HeaderText("Syncshell suggested permissions:");
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("- Sounds ");
            _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableSounds());
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("- Animations");
            _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableAnimations());
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("- VFX");
            _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableVFX());

            if (_groupJoinInfo.GroupPermissions.IsPreferDisableSounds() != _ownPermissions.DisableGroupSounds
                || _groupJoinInfo.GroupPermissions.IsPreferDisableVFX() != _ownPermissions.DisableGroupVFX
                || _groupJoinInfo.GroupPermissions.IsPreferDisableAnimations() != _ownPermissions.DisableGroupAnimations)
            {
                ImGuiHelpers.ScaledDummy(2f);
                UiSharedService.ColorText("Your current preferred default Syncshell permissions deviate from the suggested permissions:", ImGuiColors.DalamudYellow);
                ImGuiHelpers.ScaledDummy(1f);
                if (_groupJoinInfo.GroupPermissions.IsPreferDisableSounds() != _ownPermissions.DisableGroupSounds)
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("- Sounds");
                    _uiSharedService.BooleanToColoredIcon(!_ownPermissions.DisableGroupSounds);
                    ImGui.SameLine(200);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Suggested");
                    _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableSounds());
                    ImGui.SameLine();
                    using var id = ImRaii.PushId("suggestedSounds");
                    if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.ArrowRight, "Apply suggested"))
                    {
                        _ownPermissions.DisableGroupSounds = _groupJoinInfo.GroupPermissions.IsPreferDisableSounds();
                    }
                }
                if (_groupJoinInfo.GroupPermissions.IsPreferDisableAnimations() != _ownPermissions.DisableGroupAnimations)
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("- Animations");
                    _uiSharedService.BooleanToColoredIcon(!_ownPermissions.DisableGroupAnimations);
                    ImGui.SameLine(200);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Suggested");
                    _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableAnimations());
                    ImGui.SameLine();
                    using var id = ImRaii.PushId("suggestedAnims");
                    if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.ArrowRight, "Apply suggested"))
                    {
                        _ownPermissions.DisableGroupAnimations = _groupJoinInfo.GroupPermissions.IsPreferDisableAnimations();
                    }
                }
                if (_groupJoinInfo.GroupPermissions.IsPreferDisableVFX() != _ownPermissions.DisableGroupVFX)
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("- VFX");
                    _uiSharedService.BooleanToColoredIcon(!_ownPermissions.DisableGroupVFX);
                    ImGui.SameLine(200);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Suggested");
                    _uiSharedService.BooleanToColoredIcon(!_groupJoinInfo.GroupPermissions.IsPreferDisableVFX());
                    ImGui.SameLine();
                    using var id = ImRaii.PushId("suggestedVfx");
                    if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.ArrowRight, "Apply suggested"))
                    {
                        _ownPermissions.DisableGroupVFX = _groupJoinInfo.GroupPermissions.IsPreferDisableVFX();
                    }
                }
                UiSharedService.TextWrapped("Note: you do not need to apply the suggested Syncshell permissions, they are solely suggestions by the staff of the Syncshell.");
            }
            else
            {
                UiSharedService.ColorTextWrapped("Your default syncshell permissions are in line with the suggested Syncshell permissions.", ImGuiColors.HealerGreen);
            }
            ImGuiHelpers.ScaledDummy(2f);
            using (ImRaii.Disabled(_globalControlCountdown > 0 || (_groupJoinFinalizeTask != null && joinResult == null)))
            {
                if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.Plus, "Finalize and join " + _groupJoinInfo.GroupAliasOrGID))
                {
                    GroupUserPreferredPermissions joinPermissions = GroupUserPreferredPermissions.NoneSet;
                    joinPermissions.SetDisableSounds(_ownPermissions.DisableGroupSounds);
                    joinPermissions.SetDisableAnimations(_ownPermissions.DisableGroupAnimations);
                    joinPermissions.SetDisableVFX(_ownPermissions.DisableGroupVFX);
                    _groupJoinFinalizeTask = FinalizeJoinAsync(new GroupJoinDto(_groupJoinInfo.Group, _previousPassword, joinPermissions));
                    joinResult = null;
                }
                if (_globalControlCountdown > 0)
                {
                    UiSharedService.AttachToolTip($"Please read the rules before joining. ({_globalControlCountdown})");
                }
            }
            if (joinResult is { } failure)
            {
                UiSharedService.ColorTextWrapped(GetJoinFailureMessage(failure), ImGuiColors.DalamudYellow);
            }
            ImGuiHelpers.ScaledDummy(5f);
        }
    }

    private static string GetJoinFailureMessage(GroupJoinResult result) => result switch
    {
        GroupJoinResult.Banned => "You are banned from joining this Syncshell.",
        GroupJoinResult.Full => "This Syncshell is full.",
        GroupJoinResult.Locked => "This Syncshell has invites disabled.",
        GroupJoinResult.MaximumJoined => "You have reached this service's Syncshell limit.",
        GroupJoinResult.WrongPassword => "The Syncshell password or invite is invalid.",
        GroupJoinResult.Invalid => "This Syncshell is unavailable to join.",
        GroupJoinResult.AlreadyJoined => "You are already a member of this Syncshell.",
        _ => "Could not join this Syncshell."
    };
}