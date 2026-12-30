using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Ipc;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.Components;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider : ITweaksIpc
{
    private readonly HashSet<string> _priorityPairs = new(StringComparer.Ordinal);
    private IDisposable? _tweaksRegistration;
    private volatile Action<string>? _pairRemoved;
    private volatile Action<bool, bool>? _redrawChanged;
    private ICallGateProvider<Func<ulong, bool>?>? _connectTweaks;
    private ICallGateProvider<object>? _tweaksReady;

    private void RegisterTweaksIpcs()
    {
        _tweaks.PairRows.SortChanged += RefreshPairRows;
        _configService.Reloaded += NotifyRedrawSettings;
        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            _tweaks.PairRows.Clear(usersOnly: true);
            _pairRemoved?.Invoke(string.Empty);
        });
        Mediator.Subscribe<PairRemovedMessage>(this, message => _pairRemoved?.Invoke(message.Uid));
        Mediator.Subscribe<RedrawSettingsChangedMessage>(this, _ => NotifyRedrawSettings());
        _tweaksRegistration = TweaksIpc.RegisterIpcProvider(this, _pi);
        _tweaksReady = _pi.GetIpcProvider<object>("PlayerSync.Tweaks.Ready");
        _connectTweaks = _pi.GetIpcProvider<Func<ulong, bool>?>("PlayerSync.Tweaks.DisplayPriority");
        _connectTweaks.RegisterFunc(() => IsTweaksCaller() ? IsDirectPair : null);
        _tweaks.LoadedChanged += OnTweaksLoadedChanged;
        OnTweaksLoadedChanged(_tweaks.IsLoaded);
    }

    private void UnregisterTweaksIpcs()
    {
        _tweaks.LoadedChanged -= OnTweaksLoadedChanged;
        _tweaks.PairRows.SortChanged -= RefreshPairRows;
        _configService.Reloaded -= NotifyRedrawSettings;
        Interlocked.Exchange(ref _tweaksRegistration, null)?.Dispose();
        ClearTweaks();
        _connectTweaks?.UnregisterFunc();
        _connectTweaks = null;
        _tweaksReady = null;
    }

    private void OnTweaksLoadedChanged(bool loaded)
    {
        if (!loaded)
        {
            ClearTweaks();

            return;
        }

        if (_tweaksReady is { SubscriptionCount: > 0 } gate)
        {
            try
            {
                gate.SendMessage();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not notify PlayerSync Tweaks");
            }
        }
    }

    private void ClearTweaks()
    {
        _pairRemoved = null;
        _redrawChanged = null;
        _tweaks.Resources = null;
        _tweaks.MenuAction = null;
        _tweaks.PairRows.Clear();
        SetPriorityPairs([], string.Empty);
    }

    bool ITweaksIpc.SubscribeToChanges(Action<string> pairRemoved, Action<bool, bool> redrawChanged)
    {
        if (_tweaksRegistration == null || !CalledByTweaks() || pairRemoved == null || redrawChanged == null)
        {
            return false;
        }

        _pairRemoved = pairRemoved;
        _redrawChanged = redrawChanged;
        NotifyRedrawSettings();

        return true;
    }

    private void NotifyRedrawSettings()
    {
        if (_redrawChanged is not { } notify)
        {
            return;
        }

        try
        {
            var config = _configService.Current;
            notify(config.ExperimentalRedrawEnabled, config.DebugDisableExperimentalRedrawHooks);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not notify PlayerSync Tweaks of redraw settings");
        }
    }

    Func<ulong, bool>? ITweaksIpc.RegisterResources(Func<string, Guid, IEnumerable<string>, IReadOnlyDictionary<string, string>, HashSet<string>?, HashSet<string>?,
        (HashSet<string>? Swaps, Func<ushort, nint, ulong, bool, bool>? Apply)> prepare, Action<Guid> release)
    {
        if (_tweaksRegistration == null || !CalledByTweaks() || prepare == null || release == null)
        {
            return null;
        }

        _tweaks.Resources = new((uid, collection, gamePaths, mappings, excluded, changed) =>
        {
            var (swaps, apply) = prepare(uid, collection, gamePaths, mappings, excluded, changed);

            return new(swaps, apply);
        }, release);
        Mediator.Publish(new ResourceHandlerChangedMessage());

        return id => _tweaks.Resources != null && _pairManager.IsVisiblePriorityPair(id);
    }

    bool ITweaksIpc.SetPriorityPairs(string[] uids, string excludedExtension)
    {
        if (_tweaks.Resources == null || !CalledByTweaks() || uids == null || excludedExtension == null || Array.Exists(uids, string.IsNullOrWhiteSpace))
        {
            return false;
        }

        SetPriorityPairs(uids, excludedExtension);

        return true;
    }

    private void SetPriorityPairs(string[] uids, string excludedExtension)
    {
        lock (_priorityPairs)
        {
            bool changed = !_priorityPairs.SetEquals(uids);
            foreach (var uid in _priorityPairs)
            {
                if (!uids.Contains(uid, StringComparer.Ordinal))
                {
                    _pairManager.GetPairByUID(uid)?.SetLoadingPriority(false, string.Empty);
                }
            }

            _priorityPairs.Clear();
            foreach (var uid in uids)
            {
                if (_pairManager.GetPairByUID(uid) is { } pair)
                {
                    _priorityPairs.Add(uid);
                    pair.SetLoadingPriority(true, excludedExtension);
                }
            }

            if (changed)
            {
                Mediator.Publish(new VisibilityOverridesChangedMessage(null));
            }
        }
    }

    Func<string>? ITweaksIpc.SetPairAction(FontAwesomeIcon icon, string label, string clear, string reset, string tooltip, string selectedUid, Action<string>? onClick)
    {
        if (_tweaks.Resources == null || !CalledByTweaks())
        {
            return null;
        }

        if (onClick == null)
        {
            _tweaks.MenuAction = null;

            return null;
        }

        void Invoke(Pair? pair)
        {
            if (pair != null && _pairManager.GetPairByUID(pair.UserData.UID) != pair)
            {
                return;
            }

            onClick(pair?.UserData.UID ?? string.Empty);
        }

        var selected = selectedUid.Length == 0 ? null : _pairManager.GetPairByUID(selectedUid);
        var action = new IpcCallerTweaks.PairAction(icon, label, clear, reset, tooltip, selectedUid, selected, Invoke);
        _tweaks.MenuAction = action;

        return action.GetResetLabel;
    }

    private void RefreshPairRows() => Mediator.Publish(new RefreshUiMessage());

    bool ITweaksIpc.SetPairRowOverride(string id, int sortPriority, bool rgbName, (int Slot, FontAwesomeIcon Icon, Vector4 Color, string Tooltip, bool Clickable)[] items, Action<int, string> onClick)
    {
        int version = _tweaks.PairRows.Version;
        if (_tweaksRegistration == null || !CalledByTweaks() || string.IsNullOrWhiteSpace(id) || items == null || onClick == null)
        {
            return false;
        }

        PairRowItem? sound = null;
        PairRowItem? vfx = null;
        List<PairRowItem> additional = [];
        for (var i = 0; i < items.Length; i++)
        {
            var (slot, icon, color, tooltip, clickable) = items[i];
            var item = new PairRowItem(icon, color, tooltip, clickable ? i : null);
            switch ((PairRowEntry)slot)
            {
                case PairRowEntry.SoundActivity when sound == null:
                    sound = item;

                    break;
                case PairRowEntry.VfxActivity when vfx == null:
                    vfx = item;

                    break;
                case PairRowEntry.Additional:
                    additional.Add(item);

                    break;
                default:
                    return false;
            }
        }

        return _tweaks.PairRows.Set(version, id, new(sortPriority, rgbName, sound, vfx, [.. additional], onClick));
    }

    bool ITweaksIpc.SetPairRowOverrideUsers(string id, string[] uids)
    {
        int version = _tweaks.PairRows.Version;
        if (_tweaksRegistration == null || !CalledByTweaks() || string.IsNullOrWhiteSpace(id) || uids == null || Array.Exists(uids, string.IsNullOrWhiteSpace))
        {
            return false;
        }

        return _tweaks.PairRows.Set(version, id, users: [.. uids]);
    }

    private bool CalledByTweaks([CallerMemberName] string method = "")
    {
        return _tweaks.IsLoaded && string.Equals(GetCallingPlugin("Tweaks." + method)?.InternalName, IpcCallerTweaks.PluginName, StringComparison.Ordinal);
    }

    string ITweaksIpc.GetPairUid(int objectTableIndex, nint address)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || !CalledByTweaks() || !_apiController.IsConnected || _dalamudUtil.IsZoning || objectTableIndex is < 0 or >= 200)
        {
            return string.Empty;
        }

        var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(objectTableIndex);
        if (actor == null || address != 0 && actor.Address != address)
        {
            return string.Empty;
        }

        return GetPlayerUid(actor) is { } uid && _pairManager.GetPairByUID(uid) is { IsPaired: true, IsVisible: true } ? uid : string.Empty;
    }

    bool ITweaksIpc.SendNotification(string title, string message, NotificationType severity, string source, string uid)
    {
        if (_dalamudUtil.IsOnFrameworkThread || !CalledByTweaks() || severity is not (NotificationType.Info or NotificationType.Warning or NotificationType.Error))
        {
            return false;
        }

        var level = severity switch
        {
            NotificationType.Error => EventSeverity.Error,
            NotificationType.Warning => EventSeverity.Warning,
            _ => EventSeverity.Informational
        };
        var pair = string.IsNullOrEmpty(uid) ? null : _pairManager.GetPairByUID(uid);
        var entry = pair == null ? new Event(source, level, message) : new Event(pair.PlayerName, pair.UserData, source, level, message);
        Mediator.Publish(new EventMessage(entry));
        Mediator.Publish(new NotificationMessage(title, message, (MareConfiguration.Models.NotificationType)level));

        return true;
    }

    string ITweaksIpc.CyclePause(string uid, string vfxFile)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || !CalledByTweaks() || !_apiController.IsConnected || _dalamudUtil.IsZoning || string.IsNullOrEmpty(uid))
        {
            return string.Empty;
        }

        var pair = _pairManager.GetPairByUID(uid);
        if (pair is not { CanChangeAppearance: true } || !string.IsNullOrEmpty(vfxFile) && !pair.CanCycleForVfx(vfxFile))
        {
            return string.Empty;
        }

        Mediator.Publish(new CyclePauseMessage(pair.UserData));

        return pair.PlayerName ?? uid;
    }

    private bool IsDirectPair(ulong id) => _connectTweaks != null && _tweaks.IsLoaded && _pairManager.IsVisibleDirectPair(id);

    private bool IsTweaksCaller()
    {
        return _tweaks.IsLoaded && string.Equals(_connectTweaks?.GetContext()?.SourcePlugin?.InternalName, IpcCallerTweaks.PluginName, StringComparison.Ordinal);
    }
}