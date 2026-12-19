using MareSynchronos.API.Data.Enum;
using MareSynchronos.Interop;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.PlayerData.Handlers;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationHandler
{
    private sealed record AppearanceCheck(GameObjectHandler Handler, Guid Collection, HashSet<string> Paths, PairMetadataRedraw? Metadata)
    {
        public int RedrawCount;
        public bool EquipmentApplied;
    }
    private AppearanceCheck? _pendingAppearanceCheck;
    private Dictionary<string, string> _registeredPaths = [];
    private string _registeredMetadata = string.Empty;
    private bool _registrationUncommitted;

    public bool HasSyncedResource(string gamePath, string filePath)
    {
        return _penumbraCollection != null && _registeredPaths.TryGetValue(gamePath.Replace('\\', '/'), out var target) && IpcCallerPenumbra.MatchesResourcePath(target, filePath);
    }

    public bool HasSyncedVfx(string file)
    {
        if (!Path.IsPathFullyQualified(file) || _penumbraCollection is not { } collection
            || !_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out var index)
            || address != Pair.Address || !_ipcManager.Penumbra.UsesCollectionOnFramework(index, collection))
        {
            return false;
        }

        return _registeredPaths.Any(entry => entry.Key.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) && string.Equals(entry.Value.Replace('\\', '/'), file, StringComparison.OrdinalIgnoreCase));
    }

    private AppearanceCheck? PrepareAppearanceCheck(DataApplication application, Dictionary<string, string> paths, string metadata, Guid collection)
    {
        if (!application.IncrementalPlayer || application.IsAppearanceFiltered || _charaHandler is not { } handler
            || !application.CharacterDataToUpdate.TryGetValue(ObjectKind.Player, out var changes) || changes.Contains(PlayerChanges.ForcedRedraw))
        {
            return null;
        }

        // The debug switch can change while the files are downloading
        if (_configService.Current.DebugDisableExperimentalRedrawHooks)
        {
            changes.Add(PlayerChanges.ForcedRedraw);

            return null;
        }

        var pending = _pendingAppearanceCheck;
        if (!changes.Contains(PlayerChanges.ModFiles) && !changes.Contains(PlayerChanges.ModManip))
        {
            return pending;
        }

        HashSet<string>? songSwaps = null;
        var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (changes.Contains(PlayerChanges.ModFiles))
        {
            foreach (var (path, target) in paths)
            {
                if (!_registeredPaths.TryGetValue(path, out var previous) || !string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
                {
                    changedPaths.Add(path);
                }
            }

            foreach (var path in _registeredPaths.Keys)
            {
                if (!paths.ContainsKey(path))
                {
                    changedPaths.Add(path);
                }
            }

            if (application.PlayerFilePaths != null)
            {
                changedPaths.IntersectWith(application.PlayerFilePaths);
            }

            if (application.PlayerSounds != null)
            {
                songSwaps = _music.ExcludeSongSwapsFromRedraw(collection, changedPaths, application.PlayerSounds);
            }

            if (changedPaths.Any(path => !PairMetadataRedraw.IsAppearanceResource(path)))
            {
                if (Logger.IsEnabled(LogLevel.Trace)) // Collect the remaining redraw paths only for the trace
                {
                    var redrawPaths = changedPaths.Where(path => !PairMetadataRedraw.IsAppearanceResource(path));
                    Logger.LogTrace("[REDRAW] Fallback app: {app} paths: {paths}", application.ApplicationBase, string.Join(", ", redrawPaths));
                }

                changes.Add(PlayerChanges.ForcedRedraw);

                return null;
            }
        }

        PairMetadataRedraw? delta = null;
        if (changes.Contains(PlayerChanges.ModManip))
        {
            delta = PairMetadataRedraw.Compare(_registeredMetadata, metadata, Logger, application.ApplicationBase, _dataManager.GetFile);
            if (delta == null || (!delta.IsEquivalent && paths.Any(entry => entry.Key.EndsWith(".imc", StringComparison.OrdinalIgnoreCase)
                || entry.Value.EndsWith(".imc", StringComparison.OrdinalIgnoreCase))))
            {
                changes.Add(PlayerChanges.ForcedRedraw);

                return null;
            }
        }

        application.SongSwaps = songSwaps;
        if (pending != null)
        {
            changedPaths.UnionWith(pending.Paths);
        }

        return changedPaths.Count > 0 || delta is { IsEquivalent: false } ? new(handler, collection, changedPaths, delta) : null;
    }

    private enum AppearanceVerification { CheckingBindings, Complete, Superseded, WaitingForDraw, Reapplied, MappingRepaired, Redrawn, BindingsUnavailable }

    private async Task VerifyAppearanceUpdateAsync(DataApplication application, AppearanceCheck check, CancellationToken token)
    {
        IEnumerator<PairDataApplicationManager.AppearanceBindings>? scan = null;
        int scanRedrawCount = check.Handler.RedrawCount;
        int delayTicks = 10;
        bool waitedForDraw = false, mappingRepaired = false, retriedBindings = false;
        while (true)
        {
            var result = await _dalamudUtil.RunAfterFrameworkTicks(() =>
            {
                token.ThrowIfCancellationRequested();
                // File paths can be carried into a newer update. Finish registered metadata before comparing the next delta
                if (check.Metadata is not { IsEquivalent: false } && _pairDataApplicationManager.HasNewerFullUpdate(Pair, application.Sequence))
                {
                    return AppearanceVerification.Superseded;
                }

                if (_charaHandler != check.Handler || _penumbraCollection != check.Collection || _keepVanillaAppearance
                    || _dalamudUtil.IsZoning || _dalamudUtil.IsInGpose || _dalamudUtil.IsInCutscene || _dalamudUtil.IsOccupiedInCutSceneEvent)
                {
                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Appearance verification interrupted");
                }

                var outcome = AppearanceVerification.Complete;
                if (!_dalamudUtil.TryActOnFramework(Pair.ContendId, (player, address) =>
                {
                    if (check.Handler.Address != address || !_ipcManager.Penumbra.UsesCollectionOnFramework(player.ObjectIndex, check.Collection))
                    {
                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair actor or collection changed during verification");
                    }

                    var ready = _dalamudUtil.GetCharacterDrawStateFromFramework(address).State == DrawState.Ready;
                    if (!ready || scanRedrawCount != check.Handler.RedrawCount)
                    {
                        scan?.Dispose();
                        scan = null;
                        scanRedrawCount = check.Handler.RedrawCount;
                    }

                    outcome = ready ? VerifyDrawnAppearance(application, check, player.ObjectIndex, address, mappingRepaired, retriedBindings, ref scan) : AppearanceVerification.WaitingForDraw;
                }, out var reason))
                {
                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, reason ?? "Pair unavailable during verification");
                }

                return outcome;
            }, delayTicks, token).ConfigureAwait(false);

            delayTicks = result == AppearanceVerification.CheckingBindings ? 1 : 10;

            switch (result)
            {
                case AppearanceVerification.Superseded:
                    return;
                case AppearanceVerification.WaitingForDraw:
                    if (waitedForDraw || await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, Pair.ContendId, ObjectKind.Player,
                        application.ApplicationBase, 10000, token, check.Handler).ConfigureAwait(false) != DrawWaitResult.Ready)
                    {
                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair was still drawing during appearance verification");
                    }

                    waitedForDraw = true;
                    continue;
                case AppearanceVerification.MappingRepaired:
                    mappingRepaired = true;
                    continue;
                case AppearanceVerification.BindingsUnavailable:
                    retriedBindings = true;
                    continue;
                case AppearanceVerification.CheckingBindings:
                case AppearanceVerification.Reapplied:
                    continue;
                case AppearanceVerification.Redrawn:
                    try
                    {
                        await WaitForCharacterToDrawAsync(application.ApplicationBase, ObjectKind.Player, token, check.Handler).ConfigureAwait(false);
                    }
                    finally
                    {
                        check.Handler.IsRedrawingViaIpcRequest = false;
                    }

                    break;
            }

            if (ReferenceEquals(_pendingAppearanceCheck, check))
            {
                _pendingAppearanceCheck = null;
            }

            return;
        }
    }

    private AppearanceVerification VerifyDrawnAppearance(DataApplication application, AppearanceCheck check, ushort index, nint address, bool mappingRepaired, bool retriedBindings, ref IEnumerator<PairDataApplicationManager.AppearanceBindings>? scan)
    {
        var app = application.ApplicationBase;
        if (_configService.Current.DebugDisableExperimentalRedrawHooks)
        {
            return RedrawAppearance(check, app, address);
        }

        var meta = check.Metadata;
        bool alreadyRedrawn = check.Handler.RedrawCount != check.RedrawCount;
        bool staleAttributes = !alreadyRedrawn && meta?.HasStaleAttributesOnFramework(address, Logger, app) == true;
        var impact = meta?.GetEquipmentImpactOnFramework(address) ?? PairMetadataRedraw.EquipmentImpact.None;
        bool worn = impact != PairMetadataRedraw.EquipmentImpact.None;
        bool fallback = !alreadyRedrawn && impact == PairMetadataRedraw.EquipmentImpact.Redraw;
        bool? visibility = worn && meta is { CanVerifyVisibility: true } ? meta.IsVisibilityCurrentOnFramework(address, Logger, app) : null;
        bool checkAll = worn && meta is { IsVisibilityOnly: false };
        if (!fallback && !alreadyRedrawn && !check.EquipmentApplied && (staleAttributes || check.Paths.Count > 0 || checkAll || (worn && visibility != true)))
        {
            check.EquipmentApplied = _ipcManager.Glamourer.ReapplyOnFramework(index, app) || (application.CharacterData.GlamourerData.TryGetValue(ObjectKind.Player, out var glam) && _ipcManager.Glamourer.ApplyAllOnFramework(index, glam, app));
            if (check.EquipmentApplied)
            {
                _appliedChanges.Add((ObjectKind.Player, PlayerChanges.Glamourer));
                return AppearanceVerification.Reapplied;
            }

            fallback = true;
        }

        var bindings = !fallback && (checkAll || check.Paths.Count > 0) ? _pairDataApplicationManager.CheckAppearanceBindings(index, check.Paths, checkAll, _registeredPaths, app, mappingRepaired, ref scan)
            : PairDataApplicationManager.AppearanceBindings.Current;
        if (bindings == PairDataApplicationManager.AppearanceBindings.Checking)
        {
            return AppearanceVerification.CheckingBindings;
        }

        if (bindings == PairDataApplicationManager.AppearanceBindings.WrongMapping)
        {
            if (!_ipcManager.Penumbra.SetPairAppearanceOnFramework(app, check.Collection, Pair.UserData.UID, _registeredPaths, _registeredMetadata, false))
            {
                throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Could not restore the pair's Penumbra mappings.");
            }

            check.EquipmentApplied = false;
            check.RedrawCount = check.Handler.RedrawCount;

            return AppearanceVerification.MappingRepaired;
        }

        if (bindings == PairDataApplicationManager.AppearanceBindings.Unavailable && !retriedBindings)
        {
            return AppearanceVerification.BindingsUnavailable;
        }

        bool staleSound = !fallback && !alreadyRedrawn && worn && meta?.HasStaleImcSoundOnFramework(address, Logger, app) == true;
        // An unavailable resource tree alone cannot establish that redrawing would fix anything
        if (!fallback && visibility != false && !staleSound && !staleAttributes && bindings != PairDataApplicationManager.AppearanceBindings.StaleResource)
        {
            return AppearanceVerification.Complete;
        }

        Logger.LogTrace("[REDRAW] app: {app} recovery redraw fallback: {fallback} staleVisibility: {visibility} bindings: {bindings} staleImcSound: {sound} staleAttributes: {attributes}",
            app, fallback, visibility == false, bindings, staleSound, staleAttributes);

        return RedrawAppearance(check, app, address);
    }

    private AppearanceVerification RedrawAppearance(AppearanceCheck check, Guid app, nint address)
    {
        check.Handler.IsRedrawingViaIpcRequest = true;
        try
        {
            if (!_ipcManager.Penumbra.RedrawOnFramework(Logger, app, address))
            {
                throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Appearance recovery redraw failed");
            }
        }
        catch
        {
            check.Handler.IsRedrawingViaIpcRequest = false;
            throw;
        }

        _appliedChanges.Remove((ObjectKind.Player, PlayerChanges.ForcedRedraw));
        Pair.LastLoadedSoundSinceRedrawTime = null;
        Pair.LastLoadedVFXSinceRedrawTime = null;

        return AppearanceVerification.Redrawn;
    }
}