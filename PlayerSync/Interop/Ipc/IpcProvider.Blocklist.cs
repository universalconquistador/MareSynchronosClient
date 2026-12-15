namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterBlocklistIpcs()
    {
        var getUids = _pi.GetIpcProvider<string[]?>("PlayerSync.GetBlocklistUids");
        getUids.RegisterFunc(GetBlocklistUids);
        _unregisterIpcs.Add(getUids.UnregisterFunc);

        var byUid = _pi.GetIpcProvider<string, Task<bool>>("PlayerSync.AddToBlocklistByUid");
        byUid.RegisterFunc(AddToBlocklistByUid);
        _unregisterIpcs.Add(byUid.UnregisterFunc);

        var byIndex = _pi.GetIpcProvider<int, Task<bool>>("PlayerSync.AddToBlocklistByObjectTableIndex");
        byIndex.RegisterFunc(index => AddToBlocklistByUid(GetPlayerUidByIndex(index)));
        _unregisterIpcs.Add(byIndex.UnregisterFunc);

        var byName = _pi.GetIpcProvider<string, string?, Task<bool>>("PlayerSync.AddToBlocklistByPlayerName");
        byName.RegisterFunc((name, world) => RunForPlayerByName(name, world, AddToBlocklistByUid));
        _unregisterIpcs.Add(byName.UnregisterFunc);
    }

    private string[]? GetBlocklistUids()
    {
        return _apiController.IsConnected ? _apiController.GetCachedBlocklistUids() : null;
    }

    private Task<bool> AddToBlocklistByUid(string? uid)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(uid))
        {
            return Task.FromResult(false);
        }

        return Task.Run(() => _apiController.UserBlockPair(new(new(uid.Trim()), IsBlocked: true)));
    }
}
