using MareSynchronos.API.Data.Enum;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager
{
    private sealed record PendingPairRevert(string Name, Guid ApplicationId, HashSet<ObjectKind> ObjectKinds);

    private readonly Dictionary<ulong, PendingPairRevert> _pendingPairReverts = [];

    public void RevertOrQueuePairOnFramework(ulong contentId, string name, Guid applicationId, Guid? collection, IEnumerable<Guid?> profiles, HashSet<ObjectKind> objectKinds)
    {
        if (contentId != 0 && objectKinds.Count > 0 && _dalamudUtilService.IsLoggedIn)
        {
            if (_pendingPairReverts.TryGetValue(contentId, out var pending))
            {
                objectKinds.UnionWith(pending.ObjectKinds);
            }

            _pendingPairReverts[contentId] = new(name, applicationId, objectKinds);
        }

        try
        {
            if (collection is Guid collectionId)
            {
                _ipcManager.Penumbra.RemoveTemporaryCollectionOnFramework(Logger, applicationId, collectionId);
            }

            foreach (var profile in profiles)
            {
                _ipcManager.CustomizePlus.RevertByIdFromFramework(profile);
            }
        }
        finally
        {
            if (!TryRevertPendingPairOnFramework(contentId, revertByNameWhenMissing: true))
            {
                Logger.LogDebug("[{applicationId}] Queued appearance revert for {name}", applicationId, name);
            }
        }
    }

    public void UpdatePendingPairRevertsOnFramework()
    {
        if (!_dalamudUtilService.IsLoggedIn)
        {
            _pendingPairReverts.Clear();
        }

        foreach (var contentId in _pendingPairReverts.Keys.ToArray())
        {
            TryRevertPendingPairOnFramework(contentId);
        }
    }

    public bool TryRevertPendingPairOnFramework(ulong contentId, ObjectKind? applyingKind = null, bool revertByNameWhenMissing = false)
    {
        if (!_pendingPairReverts.TryGetValue(contentId, out var pending) || (applyingKind.HasValue && !pending.ObjectKinds.Contains(applyingKind.Value)))
        {
            return true;
        }

        if (!_dalamudUtilService.IsLoggedIn || _dalamudUtilService.IsZoning || _dalamudUtilService.IsInCutscene || _dalamudUtilService.IsOccupiedInCutSceneEvent || _dalamudUtilService.IsInGpose)
        {
            return false;
        }

        if (!_dalamudUtilService.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var playerAddress, out _))
        {
            if (revertByNameWhenMissing && pending.ObjectKinds.Contains(ObjectKind.Player) && !string.IsNullOrEmpty(pending.Name))
            {
                _ipcManager.Glamourer.RevertByNameOnFramework(Logger, pending.Name, pending.ApplicationId);
            }

            return false;
        }

        pending.ObjectKinds.RemoveWhere(kind => (!applyingKind.HasValue || applyingKind.Value == kind) && TryRevertPairObjectOnFramework(pending, kind, playerAddress, redraw: !applyingKind.HasValue));
        if (pending.ObjectKinds.Count == 0)
        {
            _pendingPairReverts.Remove(contentId);
            Logger.LogDebug("[{applicationId}] Finished appearance revert for {name}", pending.ApplicationId, pending.Name);

            return true;
        }

        return applyingKind.HasValue && !pending.ObjectKinds.Contains(applyingKind.Value);
    }

    private bool TryRevertPairObjectOnFramework(PendingPairRevert pending, ObjectKind kind, nint playerAddress, bool redraw)
    {
        try
        {
            var address = _dalamudUtilService.GetObjectAddressByObjectKindAndAddress(kind, playerAddress);
            if (address == nint.Zero || (kind != ObjectKind.Player && _dalamudUtilService.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(address) == null)
                || _dalamudUtilService.GetCharacterDrawStateFromFramework(address, requireRenderable: false).State != DrawState.Ready)
            {
                return false;
            }

            if (_ipcManager.Glamourer.APIAvailable && !_ipcManager.Glamourer.TryRevertOnFramework(Logger, pending.ApplicationId, address))
            {
                return false;
            }

            if (kind == ObjectKind.Player)
            {
                _ipcManager.Heels.RestoreOffsetForPlayerFromFramework(address);
                _ipcManager.Honorific.ClearTitleFromFramework(address);
                _ipcManager.Moodles.RevertStatusOnFramework(address);
                _ipcManager.PetNames.ClearPlayerDataOnFramework(address);
                _ipcManager.Loci.UnregisterActorFromFramework(address);
            }
            else
            {
                _ipcManager.Loci.UnregisterBuddyFromFramework(pending.Name, address);
            }

            if (redraw)
            {
                _ipcManager.Penumbra.RedrawOnFramework(Logger, pending.ApplicationId, address);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[{applicationId}] Could not revert {kind} for {name}", pending.ApplicationId, kind, pending.Name);

            return false;
        }
    }
}