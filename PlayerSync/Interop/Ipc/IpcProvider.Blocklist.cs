using PlayerSync.Api;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterBlocklistIpcs()
    {
        var getUids = _pi.GetIpcProvider<List<(string uid, string? reason)>?>($"PlayerSync.{nameof(IPlayerSyncApi.GetBlocklistUids)}");
        getUids.RegisterFunc(GetBlocklistUids);
        _unregisterIpcs.Add(getUids.UnregisterFunc);

        var addUid = _pi.GetIpcProvider<string, string?, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddToBlocklistByUid)}");
        addUid.RegisterFunc((uid, reason) => ChangeBlocklistByUid(uid, block: true, reason: reason));
        _unregisterIpcs.Add(addUid.UnregisterFunc);

        var addByIndex = _pi.GetIpcProvider<int, string?, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddToBlocklistByObjectTableIndex)}");
        addByIndex.RegisterFunc((index, reason) => ChangeBlocklistByUid(GetPlayerUidByIndex(index), block: true, reason: reason));
        _unregisterIpcs.Add(addByIndex.UnregisterFunc);

        var addByName = _pi.GetIpcProvider<string, string?, string?, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddToBlocklistByPlayerName)}");
        addByName.RegisterFunc((name, world, reason) => RunForPlayerByName(name, world, uid => ChangeBlocklistByUid(uid, block: true, reason: reason)));
        _unregisterIpcs.Add(addByName.UnregisterFunc);

        var removeUid = _pi.GetIpcProvider<string, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.RemoveFromBlocklistByUid)}");
        removeUid.RegisterFunc(uid => ChangeBlocklistByUid(uid, block: false));
        _unregisterIpcs.Add(removeUid.UnregisterFunc);
    }

    private List<(string uid, string? reason)>? GetBlocklistUids()
    {
        return _apiController.IsConnected ? _apiController.GetCachedBlocklistUids() : null;
    }

    private Task<bool> ChangeBlocklistByUid(string? uid, bool block, string? reason = null)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(uid))
        {
            return Task.FromResult(false);
        }

        const int maxReasonLength = 100;
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason?.Length > maxReasonLength)
        {
            reason = reason[..maxReasonLength];
        }

        return Task.Run(() => _apiController.UserBlockPair(new(new(uid.Trim()), IsBlocked: block, Reason: reason)));
    }
}