namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    public Task<bool> AddToBlocklistByUid(string uid, string? reason = null) => ChangeBlocklistByUid(uid, block: true, reason: reason);

    public Task<bool> AddToBlocklistByObjectTableIndex(int index, string? reason = null) => ChangeBlocklistByUid(GetPlayerUidByIndex(index), block: true, reason: reason);

    public Task<bool> AddToBlocklistByPlayerName(string name, string? world = null, string? reason = null) => RunForPlayerByName(name, world, uid => ChangeBlocklistByUid(uid, block: true, reason: reason));

    public Task<bool> RemoveFromBlocklistByUid(string uid) => ChangeBlocklistByUid(uid, block: false);

    public List<(string uid, string? reason)>? GetBlocklistUids()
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