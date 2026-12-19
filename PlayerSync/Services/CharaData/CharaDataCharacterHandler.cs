using MareSynchronos.Interop.Ipc;
using Dalamud.Game.ClientState.Objects.Types;
using MareSynchronos.PlayerData;
using MareSynchronos.Services.CharaData.Models;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Services;

public sealed class CharaDataCharacterHandler : DisposableMediatorSubscriberBase
{
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;
    private readonly HashSet<HandledCharaDataEntry> _handledCharaData = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<HandledCharaDataEntry> _pendingRedraws = new(ReferenceEqualityComparer.Instance);

    public IEnumerable<HandledCharaDataEntry> HandledCharaData
    {
        get
        {
            lock (_handledCharaData)
            {
                return _handledCharaData.ToArray();
            }
        }
    }

    public CharaDataCharacterHandler(ILogger<CharaDataCharacterHandler> logger, MareMediator mediator, DalamudUtilService dalamudUtilService, IpcManager ipcManager) : base(logger, mediator)
    {
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        mediator.Subscribe<GposeEndMessage>(this, (__) =>
        {
            foreach (var chara in HandledCharaData)
            {
                _ = RevertHandledCharaSafely(chara);
            }
        });
        mediator.Subscribe<CutsceneFrameworkUpdateMessage>(this, (_) => HandleCutsceneFrameworkUpdate());
    }

    public ICharacter? ResolveActorOnFramework(HandledCharaDataEntry entry)
    {
        if (entry.IsGpose && !_dalamudUtilService.IsInGpose)
        {
            return null;
        }

        var actor = _dalamudUtilService.GetCharacterFromObjectTableByIndex(entry.ObjectIndex);

        return actor?.Address == entry.Address && actor.GameObjectId == entry.GameObjectId && string.Equals(actor.Name.ToString(), entry.Name, StringComparison.Ordinal) ? actor : null;
    }

    private void RevertOnFramework(HandledCharaDataEntry entry, Guid applicationId)
    {
        try
        {
            if (entry.GlamourerApplied && ResolveActorOnFramework(entry) is { } actor && !_ipcManager.Glamourer.TryRevertOnFramework(Logger, applicationId, actor.Address))
            {
                Logger.LogWarning("Could not revert Glamourer for {name}", entry.Name);
            }
        }
        finally
        {
            if (entry.CustomizePlus is Guid profile && !_ipcManager.CustomizePlus.RevertByIdFromFramework(profile))
            {
                Logger.LogWarning("Could not remove CustomizePlus profile {profile} for {name}", profile, entry.Name);
            }
        }
    }

    private bool RedrawOnFramework(HandledCharaDataEntry entry, Guid applicationId)
    {
        if (ResolveActorOnFramework(entry) is not { } actor)
        {
            return false;
        }

        if (_ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, actor.Address))
        {
            return true;
        }

        Logger.LogWarning("Could not request a redraw for {name}", entry.Name);

        return false;
    }

    public async Task<bool> RevertCharaAsync(HandledCharaDataEntry entry, bool tracked = false)
    {
        var token = _dalamudUtilService.ApplicationStopping;
        Guid applicationId = Guid.NewGuid();
        bool reverted = false;
        await _dalamudUtilService.RunCleanupAsync(() =>
        {
            if (_dalamudUtilService.IsGameUnloading || !_dalamudUtilService.IsOnFrameworkThread)
            {
                return;
            }
            lock (_handledCharaData)
            {
                if (tracked && !_handledCharaData.Remove(entry))
                {
                    return;
                }
            }

            if (token.IsCancellationRequested)
            {
                RevertForShutdown(entry);

                return;
            }

            RevertOnFramework(entry, applicationId);
            _pendingRedraws.Add(entry);
            reverted = true;
        }).ConfigureAwait(false);

        if (!reverted)
        {
            return false;
        }

        await Task.Delay(1000, token).ConfigureAwait(false);

        bool redrawing = await _dalamudUtilService.RunOnFrameworkThread(() => _pendingRedraws.Remove(entry) && RedrawOnFramework(entry, applicationId), token).ConfigureAwait(false);

        if (redrawing)
        {
            await Task.Delay(20, token).ConfigureAwait(false);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 3000)
            {
                var state = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    var actor = ResolveActorOnFramework(entry);

                    return actor == null ? DrawState.Missing : _dalamudUtilService.GetCharacterDrawStateFromFramework(actor.Address).State;
                }, token).ConfigureAwait(false);
                if (state != DrawState.Loading)
                {
                    break;
                }

                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }

        return true;
    }

    public Task<bool> RevertHandledChara(string name, bool isGpose = false)
    {
        HandledCharaDataEntry? handled;
        lock (_handledCharaData)
        {
            handled = _handledCharaData.FirstOrDefault(entry => entry.IsGpose == isGpose && string.Equals(entry.Name, name, StringComparison.Ordinal));
        }

        return RevertHandledChara(handled);
    }

    public Task<bool> RevertHandledChara(HandledCharaDataEntry? handled) => handled == null ? Task.FromResult(false) : RevertCharaAsync(handled, tracked: true);

    public void AddHandledChara(HandledCharaDataEntry handledCharaDataEntry)
    {
        lock (_handledCharaData)
        {
            _dalamudUtilService.ApplicationStopping.ThrowIfCancellationRequested();
            _handledCharaData.Add(handledCharaDataEntry);
        }
    }

    public void UpdateHandledData(Dictionary<string, CharaDataMetaInfoExtendedDto?> newData)
    {
        foreach (var handledData in HandledCharaData)
        {
            if (newData.TryGetValue(handledData.MetaInfo.FullId, out var metaInfo) && metaInfo != null)
            {
                handledData.MetaInfo = metaInfo;
            }
        }
    }

    private async Task RevertHandledCharaSafely(HandledCharaDataEntry handled)
    {
        try
        {
            await RevertHandledChara(handled).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_dalamudUtilService.ApplicationStopping.IsCancellationRequested)
        {
            //
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert {name}", handled.Name);
        }
    }

    private void HandleCutsceneFrameworkUpdate()
    {
        if (!_dalamudUtilService.IsInGpose)
        {
            return;
        }
        foreach (var entry in HandledCharaData)
        {
            if (entry.IsGpose && _dalamudUtilService.GetGposeCharacterFromObjectTableByName(entry.Name) == null)
            {
                _ = RevertHandledCharaSafely(entry);
            }
        }
    }

    public void RevertAllOnShutdown()
    {
        UnsubscribeAll();
        HandledCharaDataEntry[] entries;
        lock (_handledCharaData)
        {
            entries = _handledCharaData.ToArray();
            _handledCharaData.Clear();
        }

        if (_dalamudUtilService.IsGameUnloading || !_dalamudUtilService.IsOnFrameworkThread)
        {
            return;
        }

        foreach (var chara in entries)
        {
            RevertForShutdown(chara);
        }

        foreach (var chara in _pendingRedraws)
        {
            RevertForShutdown(chara, redrawOnly: true);
        }

        _pendingRedraws.Clear();
    }

    private void RevertForShutdown(HandledCharaDataEntry entry, bool redrawOnly = false)
    {
        if (_dalamudUtilService.IsGameUnloading)
        {
            return;
        }
        try
        {
            var applicationId = Guid.NewGuid();
            if (!redrawOnly)
            {
                RevertOnFramework(entry, applicationId);
            }
            RedrawOnFramework(entry, applicationId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert {name} during shutdown", entry.Name);
        }
    }
}