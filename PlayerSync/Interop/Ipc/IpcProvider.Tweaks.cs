using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Ipc;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.Components;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider : ITweaksIpc
{
    private IDisposable? _tweaksRegistration;
    private ICallGateProvider<Func<ulong, bool>?>? _connectTweaks;
    private ICallGateProvider<object>? _tweaksReady;

    private void RegisterTweaksIpcs()
    {
        _tweaks.PairRows.SortChanged += RefreshPairRows;
        Mediator.Subscribe<DisconnectedMessage>(this, _ => _tweaks.PairRows.Clear(usersOnly: true));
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
        Interlocked.Exchange(ref _tweaksRegistration, null)?.Dispose();
        _tweaks.PairRows.Clear();
        _connectTweaks?.UnregisterFunc();
        _connectTweaks = null;
        _tweaksReady = null;
    }

    private void OnTweaksLoadedChanged(bool loaded)
    {
        if (!loaded)
        {
            _tweaks.PairRows.Clear();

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