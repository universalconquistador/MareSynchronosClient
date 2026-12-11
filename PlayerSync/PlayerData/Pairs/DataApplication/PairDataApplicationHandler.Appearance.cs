using MareSynchronos.API.Data;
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
        public string? SelectedSong;
        public string? PreviousSong;
        public Task<bool>? SongStarted;
    }
    private AppearanceCheck? _pendingAppearanceCheck;
    private Dictionary<string, string> _registeredPaths = [];
    private string _registeredMetadata = string.Empty;
    private bool _registrationUncommitted;

    private AppearanceCheck? PrepareAppearanceCheck(DataApplication application, CharacterData? appliedData, Dictionary<string, string> paths, string metadata, Guid collection)
    {
        if (!application.IncrementalPlayer || application.IsAppearanceFiltered || _charaHandler is not { } handler
            || !application.CharacterDataToUpdate.TryGetValue(ObjectKind.Player, out var changes) || changes.Contains(PlayerChanges.ForcedRedraw))
        {
            return null;
        }

        var pending = _pendingAppearanceCheck;
        if (!changes.Contains(PlayerChanges.ModFiles) && !changes.Contains(PlayerChanges.ModManip))
        {
            return pending;
        }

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

            if (_music.IsEnabled && pending == null && !changes.Contains(PlayerChanges.ModManip)
                && changedPaths.Contains(ExperimentalMusic.Song) && paths.TryGetValue(ExperimentalMusic.Song, out var song)
                && paths.TryGetValue(ExperimentalMusic.Cue, out var cue) && _registeredPaths.TryGetValue(ExperimentalMusic.Cue, out var previousCue)
                && string.Equals(cue, previousCue, StringComparison.OrdinalIgnoreCase))
            {
                var previousSong = _registeredPaths.GetValueOrDefault(ExperimentalMusic.Song);
                if (changedPaths.Count == 1)
                {
                    return new(handler, collection, [], null) { SelectedSong = song, PreviousSong = previousSong };
                }

                // A DJ track can replace several game paths. All of them must switch recordings together
                if (appliedData != null && changedPaths.All(path => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) && _registeredPaths.ContainsKey(path) && paths.ContainsKey(path))
                    && GetSharedSoundHash(appliedData, changedPaths) is { } oldHash && GetSharedSoundHash(application.CharacterData, changedPaths) is { } newHash
                    && !string.Equals(oldHash, newHash, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.LogTrace("[MUSIC] Receiver grouped {pathCount} SCD paths into one song change app: {app} old: {oldHash} new: {newHash}",
                        changedPaths.Count, application.ApplicationBase, oldHash, newHash);

                    return new(handler, collection, [], null) { SelectedSong = song, PreviousSong = previousSong };
                }
            }

            if (changedPaths.Any(path => !PairMetadataRedraw.IsAppearanceResource(path)))
            {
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

        if (pending != null)
        {
            changedPaths.UnionWith(pending.Paths);
        }

        return changedPaths.Count > 0 || delta is { IsEquivalent: false } ? new(handler, collection, changedPaths, delta) : null;
    }

    private static string? GetSharedSoundHash(CharacterData data, HashSet<string> changedPaths)
    {
        string? hash = null;
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in data.FileReplacements.Values.SelectMany(files => files))
        {
            foreach (var path in file.GamePaths)
            {
                if (!changedPaths.Contains(path))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(file.FileSwapPath) || string.IsNullOrWhiteSpace(file.Hash) || (hash != null && !string.Equals(hash, file.Hash, StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                hash = file.Hash;
                matched.Add(path);
            }
        }

        return matched.Count == changedPaths.Count ? hash : null;
    }

    private enum AppearanceVerification { CheckingBindings, CheckingMusic, Complete, Superseded, WaitingForDraw, Reapplied, MappingRepaired, Redrawn, BindingsUnavailable }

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
                if (check.SelectedSong == null && check.Metadata is not { IsEquivalent: false } && _pairDataApplicationManager.HasNewerFullUpdate(Pair, application.Sequence))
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
                case AppearanceVerification.CheckingMusic:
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
        var meta = check.Metadata;
        bool alreadyRedrawn = check.Handler.RedrawCount != check.RedrawCount;
        bool staleAttributes = !alreadyRedrawn && meta?.HasStaleAttributesOnFramework(address, Logger, app) == true;
        var impact = meta?.GetEquipmentImpactOnFramework(address) ?? PairMetadataRedraw.EquipmentImpact.None;
        bool worn = impact != PairMetadataRedraw.EquipmentImpact.None;
        bool fallback = !alreadyRedrawn && impact == PairMetadataRedraw.EquipmentImpact.Redraw;
        if (!alreadyRedrawn && check.SelectedSong != null)
        {
            check.SongStarted ??= _music.TryReplaceSong(index, address, check.PreviousSong, check.SelectedSong, check.Collection, app);
            if (!check.SongStarted.IsCompleted)
            {
                return AppearanceVerification.CheckingMusic;
            }

            if (check.SongStarted.IsCompletedSuccessfully && check.SongStarted.Result)
            {
                return AppearanceVerification.Complete;
            }

            Logger.LogTrace("[MUSIC] Receiver using normal redraw app: {app} actor: {actor:X}", app, address);
            fallback = true;
        }

        bool? visibility = worn && meta is { CanVerifyVisibility: true } ? meta.IsVisibilityCurrentOnFramework(address, Logger, app) : null;
        bool checkAll = worn && meta is { IsVisibilityOnly: false };
        if (!fallback && !alreadyRedrawn && !check.EquipmentApplied && (staleAttributes || check.Paths.Count > 0 || checkAll || (worn && visibility != true)))
        {
            check.EquipmentApplied = _ipcManager.Glamourer.ReapplyOnFramework(index, app) || (application.CharacterData.GlamourerData.TryGetValue(ObjectKind.Player, out var glam) && _ipcManager.Glamourer.ApplyAllOnFramework(index, glam, app));
            if (check.EquipmentApplied)
            {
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

        Pair.LastLoadedSoundSinceRedrawTime = null;
        Pair.LastLoadedVFXSinceRedrawTime = null;

        return AppearanceVerification.Redrawn;
    }
}