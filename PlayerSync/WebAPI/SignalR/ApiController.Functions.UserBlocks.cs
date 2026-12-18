using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services.Mediator;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.WebAPI;

public sealed partial class ApiController
{
    private readonly Lock _blockedPairsLock = new();
    private volatile List<UserBlockedPairDto>? _blockedPairs;
    private bool _blockedPairsUnavailable;
    private Task<List<UserBlockedPairDto>?>? _blockedPairsListTask;

    // if the server call ever fails we still want to use a cached copy
    public (IReadOnlyList<UserBlockedPairDto>? Pairs, bool IsUnavailable) BlockedPairs
    {
        get
        {
            lock (_blockedPairsLock)
            {
                return (_blockedPairs, _blockedPairsUnavailable);
            }
        }
    }

    // Used for IPC
    public List<(string uid, string? reason)>? GetCachedBlocklistUids() => _blockedPairs?.Select(pair => (pair.User.UID, pair.Reason)).ToList();

    public async Task<bool> UserBlockPair(UserBlockPairDto dto)
    {
        if (!IsConnected || _mareHub == null)
        {
            return false;
        }

        bool success;
        var action = dto.IsBlocked ? "block" : "unblock";
        try
        {
            success = await _mareHub.InvokeAsync<bool>(nameof(UserBlockPair), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to {action} UID {uid}", action, dto.User.UID);
            success = false;
        }

        if (!success)
        {
            Mediator.Publish(new NotificationMessage("Blocklist", $"Failed to {action} UID {dto.User.UID}. Check that the UID is correct.", NotificationType.Warning));

            return false;
        }

        if (dto.IsBlocked && IsConnected)
        {
            await ExecutePairUpdateAsync(() => _pairManager.RemovePair(dto.User)).ConfigureAwait(false);
        }

        await RefreshBlockedPairsAsync(dto, _applicationStopping).ConfigureAwait(false);

        return true;
    }

    public Task<List<UserBlockedPairDto>> UserGetBlockedPairs() => UserGetBlockedPairs(_applicationStopping);

    private Task<List<UserBlockedPairDto>> UserGetBlockedPairs(CancellationToken token)
    {
        CheckConnection();

        return _mareHub!.InvokeAsync<List<UserBlockedPairDto>>(nameof(UserGetBlockedPairs), token);
    }

    private async Task RefreshBlockedPairsAsync(UserBlockPairDto? changedPair = null, CancellationToken token = default)
    {
        Task<List<UserBlockedPairDto>?> blockPairsListTask;
        lock (_blockedPairsLock)
        {
            if (!IsConnected || _mareHub == null)
            {
                return;
            }

            if (changedPair != null && _blockedPairs != null)
            {
                var updatedPairs = _blockedPairs.Where(pair => !string.Equals(pair.User.UID, changedPair.User.UID, StringComparison.Ordinal)).ToList();
                if (changedPair.IsBlocked)
                {
                    updatedPairs.Add(new(changedPair.User, changedPair.Reason));
                }

                _blockedPairs = updatedPairs;
            }

            if (changedPair != null)
            {
                ClearBlockedPairPause(changedPair.User.UID);
            }

            _blockedPairsUnavailable = false;
            blockPairsListTask = TryGetBlockedPairsAsync(token);
            _blockedPairsListTask = blockPairsListTask;
        }

        var blockedPairs = await blockPairsListTask.ConfigureAwait(false);
        lock (_blockedPairsLock)
        {
            if (_blockedPairsListTask == blockPairsListTask && IsConnected)
            {
                _blockedPairs = blockedPairs ?? _blockedPairs;
                _blockedPairsUnavailable = _blockedPairs == null;
                _blockedPairsListTask = null;

                if (blockedPairs != null)
                {
                    foreach (var pair in blockedPairs)
                    {
                        ClearBlockedPairPause(pair.User.UID);
                    }
                }
            }
        }
    }

    private void ClearBlockedPairPause(string uid)
    {
        try
        {
            _serverManager.RemovePauseReasonForUid(uid);
            _serverManager.RemovePendingPauseForUid(uid);
        }
        catch { }
    }

    private async Task<List<UserBlockedPairDto>?> TryGetBlockedPairsAsync(CancellationToken token)
    {
        try
        {
            return await UserGetBlockedPairs(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not load blocked pairs");

            return null;
        }
    }
}