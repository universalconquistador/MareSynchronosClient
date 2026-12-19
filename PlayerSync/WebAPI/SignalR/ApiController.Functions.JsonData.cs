using MareSynchronos.API.Data.AdditionalTypes;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using System.Collections.Concurrent;
using System.Text.Json;


namespace MareSynchronos.WebAPI;

public partial class ApiController
{
    private readonly ConcurrentDictionary<(string PluginId, string Id, GenericPluginDataType DataType), long> _genericPluginLastSendTimes = [];

    public async Task<JsonDataResponseDto> UserSendJsonData(JsonDataTypeDto dto)
    {
        CheckConnection();
        return await _mareHub!.InvokeAsync<JsonDataResponseDto>(nameof(UserSendJsonData), dto).ConfigureAwait(false);
    }

    public async Task<GenericPluginApiResult> SendGenericPluginStateToVisiblePairsAsync(string pluginId, string id, string payload, StatePairVisibility visibility = StatePairVisibility.Everyone, string[]? targetUids = null)
    {
        // https://stackoverflow.com/questions/78775887/simplest-way-in-c-sharp-to-defer-task-execution-without-synchronization-context
        // https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.configureawaitoptions?view=net-10.0
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        var visiblePairUids = targetUids == null ? _pairManager.EnumerateVisiblePairs().Where(pair => pair.PairStateVisibility(visibility)).Select(pair => pair.UserData.UID)
            : targetUids.Where(uid => _pairManager.TryGetPairByUserData(new(uid), out var pair) && pair != null && pair.IsVisible && pair.PairStateVisibility(visibility));
        var recipients = visiblePairUids.Take(GenericPluginData.IpcMaxRecipients).ToArray();

        return await SendGenericPluginDataAsync(pluginId, id, payload, recipients, pairsArePlayerNames: false, isState: true).ConfigureAwait(false);
    }

    public async Task<GenericPluginApiResult> SendGenericPluginDataAsync(string pluginId, string id, string payload, string[] pairs, bool pairsArePlayerNames = false, bool isState = false)
    {
        if (pairs == null || pairs.Length == 0 || pairs.Length > GenericPluginData.IpcMaxRecipients)
        {
            return GenericPluginApiResult.BadRequest;
        }

        pairs = pairs.ToArray();

        // same as above, punt this from the Framework thread
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        if (!GenericPluginData.IsValid(payload))
        {
            return GenericPluginApiResult.BadRequest;
        }

        try
        {
            string[] pairUids;
            if (pairsArePlayerNames)
            {
                var playerNames = pairs.ToHashSet(StringComparer.OrdinalIgnoreCase);
                pairUids = _pairManager.EnumerateOnlinePairs()
                    .Where(pair =>
                    {
                        var playerNameWorld = pair.PlayerNameWorld;

                        return pair.IsPaired && pair.IsOnline && !string.IsNullOrEmpty(playerNameWorld) && playerNames.Contains(playerNameWorld) && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused();
                    })
                    .Select(pair => pair.UserData.UID).ToArray();
            }
            else
            {
                pairUids = pairs.Distinct(StringComparer.Ordinal).Where(uid => !string.IsNullOrWhiteSpace(uid) && _pairManager.TryGetPairByUserData(new(uid), out var pair)
                    && pair != null && pair.IsPaired && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused()).ToArray();
            }

            if (pairUids.Length == 0)
            {
                return GenericPluginApiResult.BadRequest;
            }

            var cancelAfter = Environment.TickCount64 + 500;
            while (!CanSendGenericPluginData(pluginId, id, isState))
            {
                if (Environment.TickCount64 >= cancelAfter)
                {
                    return GenericPluginApiResult.RateLimited;
                }

                await Task.Delay(100, _applicationStopping).ConfigureAwait(false);
            }

            var jsonData = JsonSerializer.Serialize(new GenericPluginData(pluginId, id, isState, payload, pairUids));
            var response = await UserSendJsonData(new(new(UID), JsonDataType.GenericPlugin, jsonData)).ConfigureAwait(false);
            if (!response.WasSuccessful)
            {
                Logger.LogDebug("An error occurred sending plugin data for {plugin}", pluginId);

                return GenericPluginApiResult.ServerError;
            }

            return GenericPluginApiResult.Success;
        }
        catch (OperationCanceledException) when (_applicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to send plugin data for {plugin}", pluginId);
        }

        return GenericPluginApiResult.UnknownError;
    }

    private bool CanSendGenericPluginData(string pluginId, string id, bool isState)
    {
        GenericPluginDataType dataType = isState ? GenericPluginDataType.State : GenericPluginDataType.Message;
        var key = (pluginId.ToUpperInvariant(), id.ToUpperInvariant(), dataType);
        var now = Environment.TickCount64;

        if (_genericPluginLastSendTimes.TryGetValue(key, out var previous))
        {
            if (now - previous < GenericPluginData.IpcSendRateLimitMs || !_genericPluginLastSendTimes.TryUpdate(key, now, previous))
            {
                return false;
            }
        }
        else if (!_genericPluginLastSendTimes.TryAdd(key, now))
        {
            return false;
        }

        return true;
    }

    public async Task SendLifestreamInviteToPair(Pair pair, AddressBookEntry? entry = null)
    {
        LifestreamParseableAddress address;
        AddressBookEntry lifestreamAddress;

        Logger.LogTrace("{service} AddressBookEntry: {entry}", nameof(SendLifestreamInviteToPair), entry);

        if (entry is null)
        {
            if (!_dalamudUtil.TryGetCurrentPlotInfo(out var ward, out var plot))
                return;

            var ownLocation = await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false);

            bool isInResedential = ward >= 0 && plot >= 0;
            bool isInApartment = ward >= 0 && ownLocation.HouseId == 100;

            Logger.LogTrace("Ward {ward} Plot {plot}", ward, plot);

            if (!(isInResedential || isInApartment))
            {
                Mediator.Publish(new NotificationMessage("Lifestream Invite", "Using current location for Lifestream invite requires you to be at a housing plot or an apartment.",
                    MareConfiguration.Models.NotificationType.Error));

                return;
            }

            var kind = _dalamudUtil.GetResidentialAetheryteByTerritoryType(ownLocation.TerritoryId);
            if (kind == null) return;

            lifestreamAddress = (
                Name: $"{_dalamudUtil.PlayerName}'s Location",
                World: (int)ownLocation.ServerId,
                City: (int)kind,
                Ward: ward + 1,
                PropertyType: isInResedential ? 0 : 1,
                Plot: isInResedential ? plot + 1 : 1,
                Apartment: (int)ownLocation.RoomId,
                ApartmentSubdivision: ownLocation.DivisionId - 1 != 0,
                AliasEnabled: true,
                Alias: "PSIPC"
                );
        }
        else
        {
            lifestreamAddress = entry.Value;
        }

        address = new(new AddressBookEntryDto(
            lifestreamAddress.Name,
            lifestreamAddress.World,
            lifestreamAddress.City,
            lifestreamAddress.Ward,
            lifestreamAddress.PropertyType,
            lifestreamAddress.Plot,
            lifestreamAddress.Apartment,
            lifestreamAddress.ApartmentSubdivision,
            lifestreamAddress.AliasEnabled,
            lifestreamAddress.Alias
            ));

        Logger.LogTrace("{service} address: {address}", nameof(SendLifestreamInviteToPair), address);

        var jsonData = System.Text.Json.JsonSerializer.Serialize(address);

        Logger.LogTrace("{service} json: {json}", nameof(SendLifestreamInviteToPair), jsonData);

        var response = await UserSendJsonData(new(pair.UserData, JsonDataType.LifestreamLocationInvite, jsonData)).ConfigureAwait(false);
        Logger.LogDebug("Lifestream Invite {1} {2}", response.WasSuccessful, response.ResponseMessage);
        if (!response.WasSuccessful && response.ResponseMessage != null)
        {
            Mediator.Publish(new NotificationMessage("Lifestream Invite", response.ResponseMessage, MareConfiguration.Models.NotificationType.Error));
        }
    }

    public async Task SendCharacterSelectNameToPair(Pair pair, string name)
    {
        var jsonData = System.Text.Json.JsonSerializer.Serialize(name);
        var response = await UserSendJsonData(new(pair.UserData, JsonDataType.CharacterSelect, jsonData)).ConfigureAwait(false);
        if (!response.WasSuccessful)
        {
            Logger.LogDebug("CharacterSelect+ name notification rejected: {response}", response.ResponseMessage);
        }
    }

    public async Task SendMoodlesRemoteApply(nint address, string data)
    {
        var pair = await _dalamudUtil.RunOnFrameworkThread(() => _pairManager.GetPairByPtr(address)).ConfigureAwait(false);
        if (pair == null)
        {
            return;
        }

        var response = await UserSendJsonData(new(pair.UserData, JsonDataType.MoodlesRemote, data)).ConfigureAwait(false);
        if (!response.WasSuccessful && response.ResponseMessage != null)
        {
            Mediator.Publish(new NotificationMessage("Moodles Apply to Target", response.ResponseMessage, MareConfiguration.Models.NotificationType.Error));
        }
    }
}
