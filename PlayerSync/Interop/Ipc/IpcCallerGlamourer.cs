using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Glamourer.Api.Enums;
using Glamourer.Api.Helpers;
using Glamourer.Api.IpcSubscribers;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerGlamourer : DisposableMediatorSubscriberBase, IIpcCaller
{
    private const string PluginName = "Glamourer";
    private volatile bool _pluginAvailable;
    private readonly ILogger<IpcCallerGlamourer> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareMediator _mareMediator;

    private readonly ApiVersion _glamourerApiVersions;
    private readonly AutoReloadGearEnabled _glamourerAutoReloadGear;
    private readonly ApplyState? _glamourerApplyAll;
    private readonly ReapplyState _glamourerReapply;
    private readonly GetStateBase64? _glamourerGetAllCustomization;
    private readonly RevertState _glamourerRevert;
    private readonly RevertStateName _glamourerRevertByName;
    private readonly UnlockState _glamourerUnlock;
    private readonly UnlockStateName _glamourerUnlockByName;
    private readonly EventSubscriber<nint>? _glamourerStateChanged;

    private readonly EventSubscriber<nint, StateChangeType> _stateChangedWithType;
    private readonly EventSubscriber<nint, StateFinalizationType> _stateFinalized;
    private readonly EventSubscriber<bool> _autoReloadGearChanged;
    private readonly EventSubscriber _initialized;
    private readonly EventSubscriber _disposed;
    private volatile bool _autoReloadGearEnabled;

    private bool _shownGlamourerUnavailable = false;
    private readonly uint LockCode = 0x73796E63;

    public IpcCallerGlamourer(ILogger<IpcCallerGlamourer> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, MareMediator mareMediator) : base(logger, mareMediator)
    {
        _glamourerApiVersions = new ApiVersion(pi);
        _glamourerAutoReloadGear = new AutoReloadGearEnabled(pi);
        _glamourerGetAllCustomization = new GetStateBase64(pi);
        _glamourerApplyAll = new ApplyState(pi);
        _glamourerReapply = new ReapplyState(pi);
        _glamourerRevert = new RevertState(pi);
        _glamourerRevertByName = new RevertStateName(pi);
        _glamourerUnlock = new UnlockState(pi);
        _glamourerUnlockByName = new UnlockStateName(pi);

        _logger = logger;
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _mareMediator = mareMediator;
        _autoReloadGearChanged = AutoReloadGearChanged.Subscriber(pi, enabled => _autoReloadGearEnabled = enabled);
        _initialized = Initialized.Subscriber(pi, () =>
        {
            // Glamourer can initialize before Dalamud reports it as loaded!
            if (_pluginAvailable)
            {
                CheckAPI();
            }
        });
        _disposed = Disposed.Subscriber(pi, () =>
        {
            APIAvailable = false;
            _autoReloadGearEnabled = false;
        });
        _pi.ActivePluginsChanged += UpdatePluginState;
        UpdatePluginState();
        CheckAPI();

        _glamourerStateChanged = StateChanged.Subscriber(pi, GlamourerChanged);
        _glamourerStateChanged.Enable();
        _stateChangedWithType = StateChangedWithType.Subscriber(pi, (actor, type) => logger.LogTrace("[REDRAW] observed Glamourer.StateChangedWithType actor: {actor:X} type: {type}", actor, type));
        _stateFinalized = StateFinalized.Subscriber(pi, (actor, type) => logger.LogTrace("[REDRAW] observed Glamourer.StateFinalized actor: {actor:X} type: {type}", actor, type));

        Mediator.Subscribe<DalamudLoginMessage>(this, s => _shownGlamourerUnavailable = false);
    }

    protected override void Dispose(bool disposing)
    {
        _pi.ActivePluginsChanged -= UpdatePluginState;
        base.Dispose(disposing);

        _initialized.Dispose();
        _disposed.Dispose();
        _autoReloadGearChanged.Dispose();
        _stateChangedWithType.Dispose();
        _stateFinalized.Dispose();
        _glamourerStateChanged?.Dispose();
    }

    public bool APIAvailable { get; private set; }
    public bool AutoReloadGearEnabled => APIAvailable && _autoReloadGearEnabled;
    public string Description => "Adds functionality to change and store appearance of players, customization and equip. Requires Penumbra to be installed and activated to work. Can also add preview options to the Changed Items tab for Penumbra.";
    public string RepoUrl => "https://raw.githubusercontent.com/Ottermandias/SeaOfStars/main/repo.json";

    private void UpdatePluginState(IActivePluginsChangedEventArgs? args = null)
    {
        if (args == null || IIpcCaller.IsPluginChange(_pi, args, PluginName))
        {
            _pluginAvailable = IIpcCaller.IsPluginLoaded(_pi, PluginName, new Version(1, 3, 0, 10));
        }
    }

    public void CheckAPI()
    {
        bool apiAvailable;
        try
        {
            apiAvailable = _pluginAvailable && _glamourerApiVersions.Invoke() is { Major: 1, Minor: >= 1 };
        }
        catch
        {
            apiAvailable = false;
        }

        if (apiAvailable && !APIAvailable)
        {
            _autoReloadGearEnabled = GetAutoReloadGearEnabled();
        }

        APIAvailable = apiAvailable;
        if (apiAvailable)
        {
            _shownGlamourerUnavailable = false;
        }
        else if (!_shownGlamourerUnavailable)
        {
            _shownGlamourerUnavailable = true;
            _mareMediator.Publish(new NotificationMessage("Glamourer inactive", "Your Glamourer installation is not active or out of date. Update Glamourer to continue to use PlayerSync. If you just updated Glamourer, ignore this message.",
                NotificationType.Error));
        }
    }

    public bool ApplyAllOnFramework(ushort index, string? customization, Guid applicationId, ApplyFlag flags = ApplyFlagEx.StateDefault)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization) || _dalamudUtil.IsZoning)
        {

            return false;
        }

        try
        {
            _logger.LogTrace("[REDRAW] request Glamourer.ApplyState app: {app} index: {index} flags: {flags}", applicationId, index, flags);
            var result = _glamourerApplyAll!.Invoke(customization, index, LockCode, flags);
            _logger.LogTrace("[REDRAW] result Glamourer.ApplyState app: {app} index: {index} result: {result}", applicationId, index, result);

            return result == GlamourerApiEc.Success;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{appid}] Failed to apply Glamourer data", applicationId);

            return false;
        }
    }

    public bool ReapplyOnFramework(ushort index, Guid app)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return false;
        }

        try
        {
            var result = _glamourerReapply.Invoke(index, LockCode, ApplyFlag.Lock);
            _logger.LogTrace("[REDRAW] app: {app} Glamourer.ReapplyState index: {index} result: {result}", app, index, result);

            return result == GlamourerApiEc.Success;
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[REDRAW] app: {app} Glamourer.ReapplyState unavailable for index: {index}", app, index);

            return false;
        }
    }

    public bool TryLockVanillaAppearanceOnFramework(ushort index, Guid applicationId)
    {
        try
        {
            var revert = _glamourerRevert.Invoke(index, LockCode);
            _logger.LogTrace("[REDRAW] vanilla Glamourer.RevertState app: {app} index: {index} result: {result}", applicationId, index, revert);
            if (revert != GlamourerApiEc.Success && revert != GlamourerApiEc.NothingDone)
            {
                return false;
            }

            var (result, customization) = _glamourerGetAllCustomization!.Invoke(index, LockCode);

            return result == GlamourerApiEc.Success && ApplyAllOnFramework(index, customization, applicationId, ApplyFlagEx.StateDefault | ApplyFlag.Once);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{appid}] Failed to lock vanilla Glamourer state", applicationId);

            return false;
        }
    }

    public string GetCharacterCustomizationOnFramework(ushort index)
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        try
        {
            return _glamourerGetAllCustomization!.Invoke(index).Item2 ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Glamourer IPC failed!");

            return string.Empty;
        }
    }

    public void RevertOnFramework(ILogger logger, Guid applicationId, nint address)
    {
        TryRevertOnFramework(logger, applicationId, address);
    }

    public unsafe bool TryRevertOnFramework(ILogger logger, Guid applicationId, nint address)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning || address == nint.Zero)
        {
            return false;
        }

        try
        {
            var chara = (Character*)address;
            var idx = chara->ObjectIndex;
            _glamourerUnlock.Invoke(idx, LockCode);

            var result = _glamourerRevert.Invoke(idx, LockCode);
            logger.LogTrace("[REDRAW] Glamourer.RevertState app: {app} index: {index} actor: {actor:X} result: {result}", applicationId, idx, address, result);

            // A rejected revert should not block normal reapplication, but it is still outstanding at unload.
            return result is GlamourerApiEc.Success or GlamourerApiEc.NothingDone
                || (!_dalamudUtil.ApplicationStopping.IsCancellationRequested && result is GlamourerApiEc.InvalidKey or GlamourerApiEc.ActorNotHuman);
        }
        catch
        {
            logger.LogWarning("[{appid}] Error during GlamourerRevert for", applicationId);

            return false;
        }
    }

    public void RevertByNameOnFramework(ILogger logger, string name, Guid applicationId)
    {
        if ((!APIAvailable) || _dalamudUtil.IsZoning)
        {
            return;
        }

        try
        {
            logger.LogDebug("[{appid}] Calling On IPC: GlamourerRevertByName", applicationId);
            _glamourerRevertByName.Invoke(name, LockCode);
            logger.LogDebug("[{appid}] Calling On IPC: GlamourerUnlockName", applicationId);
            _glamourerUnlockByName.Invoke(name, LockCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during Glamourer RevertByName");
        }
    }

    private bool GetAutoReloadGearEnabled()
    {
        try
        {
            return _glamourerAutoReloadGear.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Glamourer Auto-Reload Gear unavailable");

            return false;
        }
    }

    private void GlamourerChanged(nint address)
    {
        _mareMediator.Publish(new GlamourerChangedMessage(_dalamudUtil.GetOwnedObjectKindOnFramework(address)));
    }
}
