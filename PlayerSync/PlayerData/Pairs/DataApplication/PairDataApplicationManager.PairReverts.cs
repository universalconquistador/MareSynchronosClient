using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager
{
    private sealed record PendingPairRevert(string Name, UserData User, Guid ApplicationId)
    {
        public readonly Dictionary<ObjectKind, HashSet<PlayerChanges>> Changes = [];
        public readonly Dictionary<ObjectKind, (nint Address, ulong Id, uint BaseId)> Companions = [];
        public readonly HashSet<Guid> Collections = [];
        public readonly HashSet<Guid> Profiles = [];
        public bool Deferred;
        public bool HasResources => Collections.Count > 0 || Profiles.Count > 0;
    }

    private readonly Dictionary<ulong, PendingPairRevert> _pendingPairReverts = [];
    private (int Collections, int Profiles, int Redraws) _shutdownResources;
    private (int Blocked, int Missing, int Drawing, int Changed) _deferredReverts;

    // A disconnect can detach a handler from its pair before its framework cleanup runs
    private readonly HashSet<PairDataApplicationHandler> _activeHandlers = [];

    private bool IsGameUnloading => _dalamudUtilService.IsGameUnloading;

    public bool IsStopping => _applicationStopping.IsCancellationRequested || IsGameUnloading;

    public bool TrackPairOnFramework(PairDataApplicationHandler handler)
    {
        if (IsStopping)
        {
            return false;
        }

        _activeHandlers.Add(handler);

        return true;
    }

    public void RevertPairOnFramework(PairDataApplicationHandler handler)
    {
        if (!IsStopping && _activeHandlers.Remove(handler))
        {
            handler.RevertOnFramework();
        }
    }

    private void StopPairApplications()
    {
        _isConnected = false;
        try
        {
            CancelDataApplications();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not cancel pair applications during unload");
        }
    }

    private async Task RevertPairsOnShutdownAsync(CancellationToken cancellationToken)
    {
        int total = 0;
        bool dispatched = false;
        bool timedOut = false;
        await _dalamudUtilService.RunCleanupAsync(() =>
        {
            if (!_framework.IsInFrameworkUpdateThread || IsGameUnloading)
            {
                _activeHandlers.Clear();
                _pendingPairReverts.Clear();
                Logger.LogDebug("Skipping pair IPC cleanup because the framework is unavailable or shutting down");
                return;
            }

            dispatched = true;
            Logger.LogDebug("Reverting {count} pair handlers before plugin unload with {pending} previously pending pairs",
                _activeHandlers.Count, _pendingPairReverts.Count);
            foreach (var handler in _activeHandlers)
            {
                handler.RevertOnFramework();
            }

            _activeHandlers.Clear();
            total = _pendingPairReverts.Values.Sum(pair => pair.Changes.Count);
            UpdatePendingPairRevertsOnFramework();
        }, cancellationToken).ConfigureAwait(false);

        if (!dispatched) return;
        if (_pendingPairReverts.Count > 0 && !IsGameUnloading)
        {
            // ApplicationStopping has already been called, only a live framework can finish drawing these actors
            using var timeout = _dalamudUtilService.CreateCleanupTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(250));
            try
            {
                for (int tick = 0; tick < 3 && _pendingPairReverts.Count > 0; tick++)
                {
                    if (IsGameUnloading) break;
                    timeout.Token.ThrowIfCancellationRequested();
                    bool finalPass = tick == 2;
                    await _framework.RunOnTick(() => UpdatePendingPairRevertsOnFramework(finalPass), delayTicks: 1, cancellationToken: timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested || IsGameUnloading)
            {
                timedOut = true;
            }
        }

        if (IsGameUnloading) return;

        int players = _pendingPairReverts.Values.Count(pair => pair.Changes.ContainsKey(ObjectKind.Player));
        int remaining = _pendingPairReverts.Values.Sum(pair => pair.Changes.Count);
        int failed = remaining - _deferredReverts.Blocked - _deferredReverts.Missing - _deferredReverts.Drawing - _deferredReverts.Changed;
        int collections = _pendingPairReverts.Values.Sum(pair => pair.Collections.Count);
        int profiles = _pendingPairReverts.Values.Sum(pair => pair.Profiles.Count);
        Logger.Log(_pendingPairReverts.Count > 0 ? LogLevel.Warning : LogLevel.Debug,
            "Pair cleanup completed {completed}/{total} actor reverts. Unresolved: {players} players, {companions} companions " +
            "({blocked} blocked, {missing} missing, {drawing} drawing, {changed} identity mismatch, {failed} with IPC failures). " +
            "Removed or already absent: {collections} collections and {profiles} profiles. Still pending: {pendingCollections} collections, " +
            "{pendingProfiles} profiles. Requested {redraws} redraws. Retry deadline reached: {timedOut}",
            total - remaining, total, players, remaining - players, _deferredReverts.Blocked, _deferredReverts.Missing, _deferredReverts.Drawing,
            _deferredReverts.Changed, failed, _shutdownResources.Collections, _shutdownResources.Profiles, collections, profiles, _shutdownResources.Redraws, timedOut);
    }

    public void RevertOrQueuePairOnFramework(ulong contentId, string name, UserData user, Guid applicationId, Guid? collection, IEnumerable<Guid?> profiles,
        HashSet<(ObjectKind Kind, PlayerChanges Change)> appliedChanges, Dictionary<ObjectKind, (nint Address, ulong Id, uint BaseId)> companions)
    {
        if (!_pendingPairReverts.TryGetValue(contentId, out var pending))
        {
            pending = new(name, user, applicationId);
        }

        if (collection is Guid id && id != Guid.Empty) pending.Collections.Add(id);
        foreach (var profile in profiles)
            if (profile is Guid profileId && profileId != Guid.Empty)
            {
                pending.Profiles.Add(profileId);
            }

        if (contentId != 0 && _dalamudUtilService.IsLoggedIn)
        {
            foreach (var (kind, change) in appliedChanges)
            {
                if (!pending.Changes.TryGetValue(kind, out var affected))
                {
                    pending.Changes[kind] = affected = [];
                    if (companions.TryGetValue(kind, out var identity))
                    {
                        pending.Companions[kind] = identity;
                    }
                }

                if (change == PlayerChanges.Glamourer) 
                {
                    affected.Add(PlayerChanges.ForcedRedraw);
                }

                affected.Add(change is PlayerChanges.ModFiles or PlayerChanges.ModManip or PlayerChanges.Customize ? PlayerChanges.ForcedRedraw : change);
            }
        }

        if (!pending.HasResources && pending.Changes.Count == 0)
        {
            if (!IsStopping && !string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairDataApplicationManager), EventSeverity.Informational, "Pair cleanup completed.")));
            }

            return;
        }

        _pendingPairReverts[contentId] = pending;
        if (!_applicationStopping.IsCancellationRequested && !TryRevertPendingPairOnFramework(contentId))
        {
            if (!pending.Deferred && _dalamudUtilService.IsLoggedIn)
            {
                pending.Deferred = true;
                Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairDataApplicationManager), EventSeverity.Warning,
                    "Unable to restore the original appearance. PlayerSync will retry when the player is available.")));
            }

            Logger.LogDebug("[{applicationId}] Queued appearance revert for {name}", applicationId, name);
        }
    }

    private bool TryCleanup(Func<bool> cleanup)
    {
        if (IsGameUnloading) return false;
        try
        {
            return cleanup();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Pair cleanup IPC failed, retaining the operation");

            return false;
        }
    }

    public void UpdatePendingPairRevertsOnFramework(bool finalPass = false)
    {
        if (IsGameUnloading || !_framework.IsInFrameworkUpdateThread)
        {
            return;
        }
        _deferredReverts = default;
        foreach (var contentId in _pendingPairReverts.Keys.ToArray())
        {
            TryRevertPendingPairOnFramework(contentId, finalPass: finalPass);
        }
    }

    private void CompletePairRevert(ulong contentId, PendingPairRevert pending)
    {
        _pendingPairReverts.Remove(contentId);
        if (!IsStopping && _dalamudUtilService.IsLoggedIn)
        {
            string message = pending.Deferred ? "Previously deferred appearance restoration completed." : "Original appearance restored.";
            Mediator.Publish(new EventMessage(new Event(pending.Name, pending.User, nameof(PairDataApplicationManager), EventSeverity.Informational, message)));
        }
    }

    public bool TryRevertPendingPairOnFramework(ulong contentId, ObjectKind? applyingKind = null, bool finalPass = false)
    {
        return TryRevertPendingPairOnFramework(contentId, out _, applyingKind, finalPass);
    }

    public bool TryRevertPendingPairOnFramework(ulong contentId, out bool revertedGlamourer, ObjectKind? applyingKind = null, bool finalPass = false)
    {
        revertedGlamourer = false;
        if (IsGameUnloading || (applyingKind.HasValue && _applicationStopping.IsCancellationRequested))
        {
            return false;
        }

        if (!_pendingPairReverts.TryGetValue(contentId, out var pending)) return true;

        // GUID removal does not need a visible actor, keep only failed identifiers for the next pass
        int collections = pending.Collections.RemoveWhere(id => TryCleanup(() => _ipcManager.Penumbra.RemoveTemporaryCollectionOnFramework(Logger, pending.ApplicationId, id)));
        int profiles = pending.Profiles.RemoveWhere(id => TryCleanup(() => _ipcManager.CustomizePlus.RevertByIdFromFramework(id)));
        if (_applicationStopping.IsCancellationRequested)
        {
            _shutdownResources.Collections += collections;
            _shutdownResources.Profiles += profiles;
        }
        else if (!_dalamudUtilService.IsLoggedIn)
        {
            pending.Changes.Clear();
        }

        if (pending.Changes.Count == 0)
        {
            if (!pending.HasResources)
            {
                CompletePairRevert(contentId, pending);
            }

            return !pending.HasResources || (applyingKind.HasValue && pending.Collections.Count == 0 && !_ipcManager.CustomizePlus.APIAvailable);
        }
        if (applyingKind.HasValue && !pending.Changes.ContainsKey(applyingKind.Value))
        {
            return true;
        }

        if (!_dalamudUtilService.IsLoggedIn || _dalamudUtilService.IsZoning || _dalamudUtilService.IsInCutscene || _dalamudUtilService.IsOccupiedInCutSceneEvent || _dalamudUtilService.IsInGpose)
        {
            _deferredReverts.Blocked += pending.Changes.Count;

            return false;
        }

        // Glamourer's name lookup can also revert unrelated characters on other worlds
        if (!_dalamudUtilService.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contentId, out var playerAddress, out _))
        {
            _deferredReverts.Missing += pending.Changes.Count;

            return false;
        }

        revertedGlamourer = applyingKind.HasValue && pending.Changes[applyingKind.Value].Contains(PlayerChanges.Glamourer);
        foreach (var kind in pending.Changes.Keys)
        {
            if ((!applyingKind.HasValue || applyingKind.Value == kind) && TryRevertPairObjectOnFramework(pending, kind, playerAddress, !applyingKind.HasValue, finalPass))
            {
                pending.Changes.Remove(kind);
            }
        }

        if (pending.Changes.Count == 0 && !pending.HasResources)
        {
            CompletePairRevert(contentId, pending);
            Logger.LogDebug("[{applicationId}] Finished appearance revert for {name}", pending.ApplicationId, pending.Name);

            return true;
        }

        return applyingKind.HasValue && !pending.Changes.ContainsKey(applyingKind.Value);
    }

    private bool TryRevertPairObjectOnFramework(PendingPairRevert pending, ObjectKind kind, nint playerAddress, bool redraw, bool finalPass)
    {
        try
        {
            var address = _dalamudUtilService.GetObjectAddressByObjectKindAndAddress(kind, playerAddress);
            if (address == nint.Zero)
            {
                _deferredReverts.Missing++;

                return false;
            }
            if (kind != ObjectKind.Player)
            {
                var actor = _dalamudUtilService.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(address);
                if (actor == null)
                {
                    _deferredReverts.Missing++;

                    return false;
                }
                if (!pending.Companions.TryGetValue(kind, out var expected) || expected != (address, actor.GameObjectId, actor.BaseId))
                {
                    _deferredReverts.Changed++;
                    // A new application can supersede this entry, but never reset the replacement
                    if (!redraw) Logger.LogDebug("Skipping stale {kind} cleanup for {name}", kind, pending.Name);

                    return !redraw;
                }
            }
            if (_dalamudUtilService.GetCharacterDrawStateFromFramework(address, requireRenderable: false).State != DrawState.Ready)
            {
                _deferredReverts.Drawing++;

                return false;
            }

            var changes = pending.Changes[kind];
            void Revert(PlayerChanges change, Func<bool> cleanup, bool available = true)
            {
                // A removed optional provider must not block a fresh application
                if (changes.Contains(change) && ((!redraw && !available) || TryCleanup(cleanup)))
                {
                    changes.Remove(change);
                }
            }

            Revert(PlayerChanges.Glamourer, () => _ipcManager.Glamourer.TryRevertOnFramework(Logger, pending.ApplicationId, address));

            if (kind == ObjectKind.Player)
            {
                Revert(PlayerChanges.Heels, () => _ipcManager.Heels.RestoreOffsetForPlayerFromFramework(address), _ipcManager.Heels.APIAvailable);
                Revert(PlayerChanges.Honorific, () => _ipcManager.Honorific.ClearTitleFromFramework(address), _ipcManager.Honorific.APIAvailable);
                Revert(PlayerChanges.Moodles, () => _ipcManager.Moodles.RevertStatusOnFramework(address), _ipcManager.Moodles.APIAvailable);
                Revert(PlayerChanges.PetNames, () => _ipcManager.PetNames.ClearPlayerDataOnFramework(address), _ipcManager.PetNames.APIAvailable);
                Revert(PlayerChanges.Loci, () => _ipcManager.Loci.UnregisterActorFromFramework(address), _ipcManager.Loci.APIAvailable);
            }
            else
            {
                Revert(PlayerChanges.Loci, () => _ipcManager.Loci.UnregisterBuddyFromFramework(pending.Name, address), _ipcManager.Loci.APIAvailable);
            }

            // A fresh application handles its own redraw, on unload give dependencies a chance to recover before making the final attemt
            bool resourcesReady = !pending.HasResources || (!redraw && pending.Collections.Count == 0 && !_ipcManager.CustomizePlus.APIAvailable);
            if (changes.Contains(PlayerChanges.ForcedRedraw) && (finalPass || (resourcesReady && !changes.Contains(PlayerChanges.Glamourer))))
            {
                if (!redraw)
                {
                    changes.Remove(PlayerChanges.ForcedRedraw);
                }
                else if (TryCleanup(() => _ipcManager.Penumbra.RedrawOnFramework(Logger, pending.ApplicationId, address)))
                {
                    changes.Remove(PlayerChanges.ForcedRedraw);
                    if (_applicationStopping.IsCancellationRequested)
                    {
                        _shutdownResources.Redraws++;
                    }
                }
            }

            return changes.Count == 0;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[{applicationId}] Could not revert {kind} for {name}", pending.ApplicationId, kind, pending.Name);

            return false;
        }
    }
}