using MareSynchronos.API.Data;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Text;

namespace MareSynchronos.WebAPI;

#pragma warning disable MA0040
public partial class ApiController
{
    public async Task PushCharacterData(CharacterData data, List<UserData> visibleCharacters)
    {
        if (!IsConnected)
        {
            PublishEvent("Your character data could not be sent while disconnected.", EventSeverity.Warning, coalesce: true);

            return;
        }

        try
        {
            await PushCharacterDataInternal(data, [.. visibleCharacters]).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Upload operation was cancelled");
        }
        catch (Exception ex)
        {
            PublishEvent("Unable to send your character data to the service.", EventSeverity.Error, coalesce: true);
            Logger.LogWarning(ex, "Error during upload of files");
        }
    }

    public async Task UserAddPair(UserDto user, bool pairingNotice)
    {
        Logger.LogDebug("Sending pair request to {user} with notification: {notice}", user.User.UID, pairingNotice);
        if (!IsConnected) return;
        await _mareHub!.SendAsync(nameof(UserAddPair), user, pairingNotice).ConfigureAwait(false);
    }

    public async Task UserDelete()
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(UserDelete)).ConfigureAwait(false);
        await CreateConnectionsAsync().ConfigureAwait(false);
    }

    public async Task<AccountInfoDto> GetAccountInfo()
    {
        CheckConnection();
        return await _mareHub!.InvokeAsync<AccountInfoDto>(nameof(GetAccountInfo)).ConfigureAwait(false);
    }

    public async Task<(bool, string)> UpdateAlias(UserData? userData = null, GroupData? groupData = null)
    {
        CheckConnection();
        return await _mareHub!.InvokeAsync<(bool, string)>(nameof(UpdateAlias), userData, groupData).ConfigureAwait(false);
    }

    public Task<List<OnlineUserIdentDto>> UserGetOnlinePairs(CensusDataDto? censusDataDto) => UserGetOnlinePairs(censusDataDto, _applicationStopping);

    private async Task<List<OnlineUserIdentDto>> UserGetOnlinePairs(CensusDataDto? censusDataDto, CancellationToken token)
    {
        return await _mareHub!.InvokeAsync<List<OnlineUserIdentDto>>(nameof(UserGetOnlinePairs), censusDataDto, token).ConfigureAwait(false);
    }

    public Task<List<UserFullPairDto>> UserGetPairedClients() => UserGetPairedClients(_applicationStopping);

    private async Task<List<UserFullPairDto>> UserGetPairedClients(CancellationToken token)
    {
        return await _mareHub!.InvokeAsync<List<UserFullPairDto>>(nameof(UserGetPairedClients), token).ConfigureAwait(false);
    }

    public async Task<UserProfileDto> UserGetProfile(UserDto dto)
    {
        if (!IsConnected) return new UserProfileDto(dto.User, Disabled: false, IsNSFW: null, ProfilePictureBase64: null, Description: null);
        return await _mareHub!.InvokeAsync<UserProfileDto>(nameof(UserGetProfile), dto).ConfigureAwait(false);
    }

    public async Task UserPushData(UserCharaDataMessageDto dto)
    {
        try
        {
            await _mareHub!.InvokeAsync(nameof(UserPushData), dto).ConfigureAwait(false);
            string data = dto.AddonPlugin.HasValue ? $"updated {dto.AddonPlugin} data" : "character data";
            PublishEvent($"Submitted your {data} for {dto.Recipients.Count} visible {(dto.Recipients.Count == 1 ? "pair" : "pairs")}.", coalesce: dto.AddonPlugin.HasValue);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException && !_applicationStopping.IsCancellationRequested)
            {
                PublishEvent("Unable to send your character data to the service.", EventSeverity.Error, coalesce: true);
            }

            Logger.LogWarning(ex, "Failed to Push character data");
        }
    }

    public Task SetBulkPermissions(BulkPermissionsDto dto) => TrySetBulkPermissions(dto);

    private async Task<bool> TrySetBulkPermissions(BulkPermissionsDto dto)
    {
        CheckConnection();

        try
        {
            await _mareHub!.InvokeAsync(nameof(SetBulkPermissions), dto).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to set permissions");

            return false;
        }
    }

    public async Task UserRemovePair(UserDto userDto)
    {
        if (!IsConnected) return;
        await _mareHub!.SendAsync(nameof(UserRemovePair), userDto).ConfigureAwait(false);
    }

    public Task UserSetPairPermissions(UserPermissionsDto userPermissions) => TrySetPairPermissions(userPermissions);

    private Task<bool> TrySetPairPermissions(UserPermissionsDto userPermissions)
    {
        return TrySetBulkPermissions(new(new(StringComparer.Ordinal)
        {
            { userPermissions.User.UID, userPermissions.Permissions }
        }, new(StringComparer.Ordinal)));
    }

    public async Task UserSetProfile(UserProfileDto userDescription)
    {
        if (!IsConnected) return;
        await _mareHub!.SendAsync(nameof(UserSetProfile), userDescription).ConfigureAwait(false);
    }

    public async Task UserUpdateDefaultPermissions(DefaultPermissionsDto defaultPermissionsDto)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(UserUpdateDefaultPermissions), defaultPermissionsDto).ConfigureAwait(false);
    }

    public async Task UserUpdatePreferences(UserPreferencesDto userPreferencesDto)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(UserUpdatePreferences), userPreferencesDto).ConfigureAwait(false);
    }

    public async Task UserMakePairRequest(UserPairRequestDto request)
    {
        if (!IsConnected)
        {
            return;
        }

        if (request.UserData != null)
        {
            var (blockedPairs, isUnavailable) = BlockedPairs;
            if (blockedPairs == null)
            {
                var message = isUnavailable ? "Blocklist load failed. Reconnect before sending a pair request."
                    : "Wait for the blocklist to finish loading before sending a pair request.";
                Mediator.Publish(new NotificationMessage("Pair Request", message, NotificationType.Error));

                return;
            }

            var target = request.UserData.UID;
            var blockedPair = string.IsNullOrEmpty(target) ? null : blockedPairs.FirstOrDefault(pair => string.Equals(pair.User.UID, target, StringComparison.Ordinal) 
                || string.Equals(pair.User.Alias, target, StringComparison.Ordinal));
            if (blockedPair != null)
            {
                Mediator.Publish(new NotificationMessage("Pair Request", $"Unable to send pair request, UID {blockedPair.User.UID} is blocked.", NotificationType.Error));

                return;
            }
        }

        if (request.RequestTargetIdent != null)
        {
            var name = _dalamudUtil.FindPlayerByNameHash(request.RequestTargetIdent);
            _serverManager.AddPendingRequestForIdent(request.RequestTargetIdent, name ?? "");
        }
        else if (request.UserData != null)
        {
            var pair = _pairManager.GetPairByUID(request.UserData.UID);
            if (pair != null)
            {
                _serverManager.AddPendingRequestForIdent(pair.HashedCID, pair.PlayerName ?? "No Name");
            }
        }
        else
        {
            Logger.LogDebug("No valid ident or name was available for pair request.");
        }

        await UserMakePairRequestInternal(request).ConfigureAwait(false);
    }

    private async Task UserMakePairRequestInternal(UserPairRequestDto request)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(UserMakePairRequest), request).ConfigureAwait(false);
    }

    public async Task UserRejectPairRequest(UserPairRequestDto request)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(UserRejectPairRequest), request).ConfigureAwait(false);
    }

    public async Task GroupUserInvite(GroupPairDto dto)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(GroupUserInvite), dto).ConfigureAwait(false);
    }

    public async Task GroupUserRejectInvite(GroupJoinInviteDto dto)
    {
        CheckConnection();
        await _mareHub!.SendAsync(nameof(GroupUserRejectInvite), dto).ConfigureAwait(false);
    }

    private async Task PushCharacterDataInternal(CharacterData character, List<UserData> visibleCharacters)
    {
        Logger.LogInformation("Pushing character data for {hash} to {charas}", character.DataHash.Value, string.Join(", ", visibleCharacters.Select(c => c.AliasOrUID)));
        StringBuilder sb = new();
        foreach (var kvp in character.FileReplacements.ToList())
        {
            sb.AppendLine($"FileReplacements for {kvp.Key}: {kvp.Value.Count}");
        }
        foreach (var item in character.GlamourerData)
        {
            sb.AppendLine($"GlamourerData for {item.Key}: {!string.IsNullOrEmpty(item.Value)}");
        }
        Logger.LogDebug("Chara data contained: {nl} {data}", Environment.NewLine, sb.ToString());

        await UserPushData(new(visibleCharacters, character, null)).ConfigureAwait(false);
    }
}
#pragma warning restore MA0040