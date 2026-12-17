using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace PlayerSync.Services;

public class CharacterSelectHandler : DisposableMediatorSubscriberBase
{
    private readonly MareConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairManager _pairManager;
    private readonly ApiController _apiController;
    private readonly IpcManager _ipcManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IPlayerState _playerState;
    private readonly HashSet<(string Service, string Sender, string Recipient)> _sent = [];
    private readonly HashSet<(string Service, string Sender, string Name)> _received = [];

    public CharacterSelectHandler(ILogger logger, MareMediator mediator, MareConfigService configService, DalamudUtilService dalamudUtil,
        PairManager pairManager, ApiController apiController, IpcManager ipcManager, ServerConfigurationManager serverConfigurationManager,
        IPlayerState playerState) : base(logger, mediator)
    {
        _configService = configService;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _apiController = apiController;
        _ipcManager = ipcManager;
        _serverConfigurationManager = serverConfigurationManager;
        _playerState = playerState;
    }

    // PlayerSync does NOT read your chats, this only grabs the target of who the tell is to for the purpsoe of CharacterSelect+ notifications (if enabled)
    public void OnChatMessage(IHandleableChatMessage message)
    {
        if (message.LogKind != XivChatType.TellOutgoing || !_configService.Current.SendCharacterSelectNameNotifications || !_apiController.IsConnected || !_ipcManager.CharacterSelect.APIAvailable)
        {
            return;
        }

        // The sender field of an outgoing tell contains the recipient link, never inspect the tell text
        var target = message.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault();
        if (target == null)
        {
            return;
        }

        uint worldId = target.World.RowId;
        if (worldId != 0)
        {
            _ = SendNameAsync(target.PlayerName, worldId);
        }
    }

    private async Task SendNameAsync(string recipient, uint worldId)
    {
        try
        {
            var notification = await _dalamudUtil.RunOnFrameworkThread(() => GetNotification(recipient, worldId)).ConfigureAwait(false);
            if (notification is { } data)
            {
                await Task.Run(() => _apiController.SendCharacterSelectNameToPair(data.Pair, data.Name)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to send CharacterSelect+ name notification!");
        }
    }

    private (Pair Pair, string Name)? GetNotification(string recipient, uint worldId)
    {
        if (!_apiController.IsConnected || !_configService.Current.SendCharacterSelectNameNotifications || _dalamudUtil.IsZoning)
        {
            return null;
        }

        var pair = _pairManager.EnumerateOnlinePairs().FirstOrDefault(p => p.IsVisible && string.Equals(p.PlayerName, recipient, StringComparison.OrdinalIgnoreCase) && _dalamudUtil.GetPlayerHomeWorldIdOnFramework(p.ContendId) == worldId);
        if (pair == null || !CanNotify(pair))
        {
            return null;
        }

        var key = (_serverConfigurationManager.RealApiUrl, _apiController.UID, pair.UserData.UID); // dev/prod, secondary UIDs, etc.
        if (_sent.Contains(key))
        {
            return null;
        }

        var name = _ipcManager.CharacterSelect.GetSyncedName();
        if (name == null || !IsCustomName(name, _playerState.CharacterName))
        {
            return null;
        }

        _sent.Add(key);

        return (pair, name);
    }

    public void ProcessCharacterSelectMessage(JsonDataTypeDto dto)
    {
        if (_configService.Current.DisableCharacterSelectNameNotifications || !_apiController.IsConnected || dto.JsonData is not { Length: > 0 and <= 1024 } 
            || dto.UserData == null || !_pairManager.TryGetPairByUserData(dto.UserData, out var pair) || pair == null || !CanNotify(pair))
        {
            return;
        }

        try
        {
            if (_ipcManager.CharacterSelect.APIAvailable)
            {
                return;
            }

            var name = JsonSerializer.Deserialize<string>(dto.JsonData)?.Trim();
            var actualName = pair.PlayerName;
            if (name != null && actualName != null && IsCustomName(name, actualName) && _received.Add((_serverConfigurationManager.RealApiUrl, pair.UserData.UID, name.ToUpperInvariant())))
            {
                Mediator.Publish(new NotificationMessage(actualName, name, NotificationType.CharacterSelect));
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not process CharacterSelect+ name notification!");
        }
    }

    private static bool CanNotify(Pair pair) => pair.HasCachedPlayer && pair.IsOnline && pair.IsPaired && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused();

    private static bool IsCustomName(string name, string actualName) =>
        !string.IsNullOrWhiteSpace(actualName) && !string.IsNullOrWhiteSpace(name) && name.Length <= 128
        && !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
        && !string.Equals(name, actualName, StringComparison.OrdinalIgnoreCase);
}