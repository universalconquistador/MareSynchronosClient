using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.CharaData;
using MareSynchronos.API.Dto.Emote;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.API.Dto.Stage;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.WebAPI;

public partial class ApiController
{
    public Task Client_GroupChangePermissions(GroupPermissionDto groupPermission)
    {
        Logger.LogTrace("Client_GroupChangePermissions: {perm}", groupPermission);
        return ExecutePairUpdateAsync(() => _pairManager.SetGroupPermissions(groupPermission));
    }

    public Task Client_GroupChangeUserPairPermissions(GroupPairUserPermissionDto dto)
    {
        Logger.LogDebug("Client_GroupChangeUserPairPermissions: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.UpdateGroupPairPermissions(dto));
    }

    public Task Client_GroupDelete(GroupDto groupDto)
    {
        Logger.LogTrace("Client_GroupDelete: {dto}", groupDto);
        return ExecutePairUpdateAsync(() => _pairManager.RemoveGroup(groupDto.Group));
    }

    public Task Client_GroupPairChangeUserInfo(GroupPairUserInfoDto userInfo)
    {
        Logger.LogTrace("Client_GroupPairChangeUserInfo: {dto}", userInfo);
        return ExecutePairUpdateAsync(() =>
        {
            if (string.Equals(userInfo.UID, UID, StringComparison.Ordinal))
            {
                _pairManager.SetGroupStatusInfo(userInfo);
                Mediator.Publish(new GroupMembershipChanged(userInfo));
            }
            else
            {
                _pairManager.SetGroupPairStatusInfo(userInfo);
            }
        });
    }

    public Task Client_GroupPairJoined(GroupPairFullInfoDto groupPairInfoDto)
    {
        Logger.LogTrace("Client_GroupPairJoined: {dto}", groupPairInfoDto);
        return ExecutePairUpdateAsync(() => _pairManager.AddGroupPair(groupPairInfoDto));
    }

    public Task Client_GroupPairLeft(GroupPairDto groupPairDto)
    {
        Logger.LogTrace("Client_GroupPairLeft: {dto}", groupPairDto);
        return ExecutePairUpdateAsync(() => _pairManager.RemovePairConnection(groupPairDto.User, groupPairDto.Group.GID));
    }

    public Task Client_GroupSendFullInfo(GroupFullInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendFullInfo: {dto}", groupInfo);
        return ExecutePairUpdateAsync(() => _pairManager.AddGroup(groupInfo));
    }

    public Task Client_GroupSendInfo(GroupInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendInfo: {dto}", groupInfo);
        return ExecutePairUpdateAsync(() => _pairManager.SetGroupInfo(groupInfo));
    }

    public Task Client_ReceiveServerMessage(MessageSeverity messageSeverity, string message)
    {
        switch (messageSeverity)
        {
            case MessageSeverity.Error:
                PublishEvent($"Service error: {message}", EventSeverity.Error, coalesce: true);
                Mediator.Publish(new NotificationMessage("Warning from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Error, TimeSpan.FromSeconds(7.5)));
                break;

            case MessageSeverity.Warning:
                PublishEvent($"Service warning: {message}", EventSeverity.Warning, coalesce: true);
                Mediator.Publish(new NotificationMessage("Warning from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Warning, TimeSpan.FromSeconds(7.5)));
                break;

            case MessageSeverity.Information:
                if (_doNotNotifyOnNextInfo)
                {
                    _doNotNotifyOnNextInfo = false;
                    break;
                }
                Mediator.Publish(new NotificationMessage("Info from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Info, TimeSpan.FromSeconds(5)));
                break;
        }

        return Task.CompletedTask;
    }

    public Task Client_ReceivePairingMessage(UserDto dto)
    {
        Logger.LogDebug("Got a request to pair from {uid}", dto.User.UID);
        var pair = _pairManager.GetPairByUID(dto.User.UID);
        if (pair == null) return Task.CompletedTask;
        var player = string.IsNullOrEmpty(pair.PlayerName) ? dto.User.AliasOrUID : pair.PlayerName;
        Logger.LogDebug("Got a request to pair from {uid} mapping to {player}.", dto.User.UID, player);

        Mediator.Publish(new NotificationMessage("Incoming direct pair request.",
                $"Player {player} would like to pair. To accept, right click their character, or use the triple-dot menu next to their name, and select \"Pair individually\".", NotificationType.Info, TimeSpan.FromSeconds(15)));

        return Task.CompletedTask;
    }

    public Task Client_UpdateSystemInfo(SystemInfoDto systemInfo)
    {
        SystemInfoDto = systemInfo;
        return Task.CompletedTask;
    }

    public Task Client_UpdateUserIndividualPairStatusDto(UserIndividualPairStatusDto dto)
    {
        Logger.LogDebug("Client_UpdateUserIndividualPairStatusDto: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.UpdateIndividualPairStatus(dto));
    }

    public Task Client_UserAddClientPair(UserPairDto dto)
    {
        Logger.LogDebug("Client_UserAddClientPair: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.AddUserPair(dto));
    }

    public Task Client_UserReceiveCharacterData(OnlineUserCharaDataDto dataDto)
    {
        Logger.LogTrace("Client_UserReceiveCharacterData: {user}", dataDto.User);
        return ExecutePairUpdateAsync(() => _pairDataApplicationManager.ProcessIncommingCharacterDataDto(dataDto));
    }

    public Task Client_UserReceiveUploadStatus(UserDto dto)
    {
        Logger.LogTrace("Client_UserReceiveUploadStatus: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.ReceiveUploadStatus(dto));
    }

    public Task Client_UserRemoveClientPair(UserDto dto)
    {
        Logger.LogDebug("Client_UserRemoveClientPair: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.RemovePairConnection(dto.User));
    }

    public Task Client_UserSendOffline(UserDto dto)
    {
        Logger.LogDebug("Client_UserSendOffline: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.MarkPairOffline(dto.User), isOnlineStatusUpdate: true);
    }

    public Task Client_UserSendOnline(OnlineUserIdentDto dto)
    {
        Logger.LogDebug("Client_UserSendOnline: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.MarkPairOnline(dto), isOnlineStatusUpdate: true);
    }

    public Task Client_UserUpdateDefaultPermissions(DefaultPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateDefaultPermissions: {dto}", dto);
        _connectionDto!.DefaultPreferredPermissions = dto;
        return Task.CompletedTask;
    }

    public Task Client_UserUpdatePreferences(UserPreferencesDto dto)
    {
        Logger.LogDebug("Client_UserUpdatePreferences: {dto}", dto);
        _connectionDto!.UserPreferences = dto;
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateOtherPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateOtherPairPermissions: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.UpdatePairPermissions(dto));
    }

    public Task Client_UserUpdateProfile(UserDto dto)
    {
        Logger.LogDebug("Client_UserUpdateProfile: {dto}", dto);
        ExecuteSafely(() => Mediator.Publish(new ClearProfileDataMessage(dto.User, true)));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateSelfPairPermissions: {dto}", dto);
        return ExecutePairUpdateAsync(() => _pairManager.UpdateSelfPairPermissions(dto));
    }

    public Task Client_GposeLobbyJoin(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyJoin: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GposeLobbyUserJoin(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyLeave(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyLeave: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyUserLeave(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushCharacterData(CharaDataDownloadDto charaDownloadDto)
    {
        Logger.LogDebug("Client_GposeLobbyPushCharacterData: {dto}", charaDownloadDto.Uploader);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveCharaData(charaDownloadDto)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushPoseData(UserData userData, PoseData poseData)
    {
        Logger.LogDebug("Client_GposeLobbyPushPoseData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceivePoseData(userData, poseData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushWorldData(UserData userData, WorldData worldData)
    {
        //Logger.LogDebug("Client_GposeLobbyPushWorldData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveWorldData(userData, worldData)));
        return Task.CompletedTask;
    }

    public Task Client_BroadcastListeningChanged(bool isListening)
    {
        ExecuteSafely(() => Mediator.Publish(new BroadcastListeningChanged(isListening)));
        return Task.CompletedTask;
    }

    public Task Client_UpdatePairRequests(UserPairRequestsDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new PairRequestsUpdateMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_UpdateGroupInvites(GroupJoinInvitesDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new UpdateGroupInvitesMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_UpdateEmoteSyncUsers(EmoteResponseDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new EmoteSyncUpdateMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_StartEmoteSyncGroup(ScheduledEmoteActionDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new EmoteSyncStartMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_ProcessJsonDataType(JsonDataTypeDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new JsonDataTypeMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_StageSubscriptionsChanged(StageFullInfoDto[] addedSubscribedStages, string[] removedSubscribedStageIds)
    {
        ExecuteSafely(() => Mediator.Publish(new StageSubscriptionsChangedMessage(addedSubscribedStages, removedSubscribedStageIds)));
        return Task.CompletedTask;
    }

    public Task Client_StageSubscribedContentsChanged(string stageId, StageContentsDto newContents)
    {
        ExecuteSafely(() => Mediator.Publish(new StageSubscribedContentsChangedMessage(stageId, newContents)));
        return Task.CompletedTask;
    }

    public Task Client_StageSubscribedStateChanged(string stageId, StageStateDto newState)
    {
        ExecuteSafely(() => Mediator.Publish(new StageSubscribedStateChangedMessage(stageId, newState)));
        return Task.CompletedTask;
    }

    public void OnGroupChangePermissions(Action<GroupPermissionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupChangePermissions), act);
    }

    public void OnGroupChangeUserPairPermissions(Action<GroupPairUserPermissionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupChangeUserPairPermissions), act);
    }

    public void OnGroupDelete(Action<GroupDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupDelete), act);
    }

    public void OnGroupPairChangeUserInfo(Action<GroupPairUserInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairChangeUserInfo), act);
    }

    public void OnGroupPairJoined(Action<GroupPairFullInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairJoined), act);
    }

    public void OnGroupPairLeft(Action<GroupPairDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairLeft), act);
    }

    public void OnGroupSendFullInfo(Action<GroupFullInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupSendFullInfo), act);
    }

    public void OnGroupSendInfo(Action<GroupInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupSendInfo), act);
    }

    public void OnReceiveServerMessage(Action<MessageSeverity, string> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ReceiveServerMessage), act);
    }

    public void OnReceivePairingMessage(Action<UserDto> act)
    {
        Logger.LogDebug("ReceievedPairingMessage");
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ReceivePairingMessage), act);
    }

    public void OnUpdateSystemInfo(Action<SystemInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateSystemInfo), act);
    }

    public void OnUpdateUserIndividualPairStatusDto(Action<UserIndividualPairStatusDto> action)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateUserIndividualPairStatusDto), action);
    }

    public void OnUserAddClientPair(Action<UserPairDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserAddClientPair), act);
    }

    public void OnUserDefaultPermissionUpdate(Action<DefaultPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateDefaultPermissions), act);
    }

    public void OnUserUpdatePreferences(Action<UserPreferencesDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdatePreferences), act);
    }

    public void OnUserReceiveCharacterData(Action<OnlineUserCharaDataDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserReceiveCharacterData), act);
    }

    public void OnUserReceiveUploadStatus(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserReceiveUploadStatus), act);
    }

    public void OnUserRemoveClientPair(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserRemoveClientPair), act);
    }

    public void OnUserSendOffline(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserSendOffline), act);
    }

    public void OnUserSendOnline(Action<OnlineUserIdentDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserSendOnline), act);
    }

    public void OnUserUpdateOtherPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateOtherPairPermissions), act);
    }

    public void OnUserUpdateProfile(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateProfile), act);
    }

    public void OnUserUpdateSelfPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateSelfPairPermissions), act);
    }

    public void OnGposeLobbyJoin(Action<UserData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyJoin), act);
    }

    public void OnGposeLobbyLeave(Action<UserData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyLeave), act);
    }

    public void OnGposeLobbyPushCharacterData(Action<CharaDataDownloadDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushCharacterData), act);
    }

    public void OnGposeLobbyPushPoseData(Action<UserData, PoseData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushPoseData), act);
    }

    public void OnGposeLobbyPushWorldData(Action<UserData, WorldData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushWorldData), act);
    }

    public void OnBroadcastListeningChanged(Action<bool> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_BroadcastListeningChanged), act);
    }

    public void OnUpdatePairRequests(Action<UserPairRequestsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdatePairRequests), act);
    }

    public void OnUpdateGroupInvites(Action<GroupJoinInvitesDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateGroupInvites), act);
    }

    public void OnUpdateEmoteSyncUsers(Action<EmoteResponseDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateEmoteSyncUsers), act);
    }

    public void OnStartEmoteSyncGroup(Action<ScheduledEmoteActionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_StartEmoteSyncGroup), act);
    }

    public void OnProcessJsonDataType(Action<JsonDataTypeDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ProcessJsonDataType), act);
    }

    public void OnStageSubscriptionsChanged(Action<StageFullInfoDto[], string[]> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_StageSubscriptionsChanged), act);
    }

    public void OnStageSubscribedContentsChanged(Action<string, StageContentsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_StageSubscribedContentsChanged), act);
    }

    public void OnStageSubscribedStateChanged(Action<string, StageStateDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_StageSubscribedStateChanged), act);
    }

    // this is to deal with concurrency issues and users appearing on/offline
    private Task ExecutePairUpdateAsync(Action update, bool isOnlineStatusUpdate = false)
    {
        return _pairManager.RunPairUpdateAsync(() => ExecuteSafely(update), isOnlineStatusUpdate: isOnlineStatusUpdate);
    }

    private void ExecuteSafely(Action act)
    {
        try
        {
            act();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error on executing safely");
        }
    }
}
