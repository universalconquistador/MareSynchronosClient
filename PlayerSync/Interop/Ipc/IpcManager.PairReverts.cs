using MareSynchronos.API.Data.Enum;
using MareSynchronos.PlayerData;
using MareSynchronos.Services;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed partial class IpcManager
{
    private sealed record PendingPairRevert(string Name, Guid ApplicationId, HashSet<ObjectKind> ObjectKinds);

    private readonly Dictionary<ulong, PendingPairRevert> _pendingPairReverts = [];

    public void RevertOrQueuePairOnFramework(DalamudUtilService dalamudUtil, ulong contentId, string name, Guid applicationId, Guid? collection, IEnumerable<Guid?> profiles, HashSet<ObjectKind> objectKinds)
    {
        if (contentId != 0 && objectKinds.Count > 0 && dalamudUtil.IsLoggedIn)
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
                Penumbra.RemoveTemporaryCollectionOnFramework(Logger, applicationId, collectionId);
            }

            foreach (var profile in profiles)
            {
                CustomizePlus.RevertByIdFromFramework(profile);
            }
        }
        finally
        {
            if (!TryRevertPendingPairOnFramework(dalamudUtil, contentId, revertByNameWhenMissing: true))
            {
                Logger.LogDebug("[{applicationId}] Queued appearance revert for {name}", applicationId, name);
            }
        }
    }

    public void UpdatePendingPairRevertsOnFramework(DalamudUtilService dalamudUtil)
    {
        if (!dalamudUtil.IsLoggedIn)
        {
            _pendingPairReverts.Clear();
        }

        foreach (var contentId in _pendingPairReverts.Keys.ToArray())
        {
            TryRevertPendingPairOnFramework(dalamudUtil, contentId);
        }
    }

    public bool TryRevertPendingPairOnFramework(DalamudUtilService dalamudUtil, ulong contentId, ObjectKind? applyingKind = null, bool revertByNameWhenMissing = false)
    {
        if (!_pendingPairReverts.TryGetValue(contentId, out var pending) || (applyingKind.HasValue && !pending.ObjectKinds.Contains(applyingKind.Value)))
        {
            return true;
        }

        if (!dalamudUtil.IsLoggedIn || dalamudUtil.IsZoning || dalamudUtil.IsInCutscene || dalamudUtil.IsOccupiedInCutSceneEvent || dalamudUtil.IsInGpose)
        {
            return false;
        }

        if (!dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var playerAddress, out _))
        {
            if (revertByNameWhenMissing && pending.ObjectKinds.Contains(ObjectKind.Player) && !string.IsNullOrEmpty(pending.Name))
            {
                Glamourer.RevertByNameOnFramework(Logger, pending.Name, pending.ApplicationId);
            }

            return false;
        }

        pending.ObjectKinds.RemoveWhere(kind => (!applyingKind.HasValue || applyingKind.Value == kind) && TryRevertPairObjectOnFramework(dalamudUtil, pending, kind, playerAddress, redraw: !applyingKind.HasValue));
        if (pending.ObjectKinds.Count == 0)
        {
            _pendingPairReverts.Remove(contentId);
            Logger.LogDebug("[{applicationId}] Finished appearance revert for {name}", pending.ApplicationId, pending.Name);

            return true;
        }

        return applyingKind.HasValue && !pending.ObjectKinds.Contains(applyingKind.Value);
    }

    private bool TryRevertPairObjectOnFramework(DalamudUtilService dalamudUtil, PendingPairRevert pending, ObjectKind kind, nint playerAddress, bool redraw)
    {
        try
        {
            var address = dalamudUtil.GetObjectAddressByObjectKindAndAddress(kind, playerAddress);
            if (address == nint.Zero || (kind != ObjectKind.Player && dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(address) == null) 
                || dalamudUtil.GetCharacterDrawStateFromFramework(address, requireRenderable: false).State != DrawState.Ready)
            {
                return false;
            }

            if (Glamourer.APIAvailable && !Glamourer.TryRevertOnFramework(Logger, pending.ApplicationId, address))
            {
                return false;
            }

            if (kind == ObjectKind.Player)
            {
                Heels.RestoreOffsetForPlayerFromFramework(address);
                Honorific.ClearTitleFromFramework(address);
                Moodles.RevertStatusOnFramework(address);
                PetNames.ClearPlayerDataOnFramework(address);
                Loci.UnregisterActorFromFramework(address);
            }
            else
            {
                Loci.UnregisterBuddyFromFramework(pending.Name, address);
            }

            if (redraw)
            {
                Penumbra.RedrawOnFramework(Logger, pending.ApplicationId, address);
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