using Dalamud.Plugin.Ipc;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private ICallGateProvider<ulong[], bool, string, bool>? _temporaryAppearanceFilters;
    private ICallGateProvider<object>? _visibilityOverridesChanged;

    private void RegisterTweaksIpcs()
    {
        _temporaryAppearanceFilters = _pi.GetIpcProvider<ulong[], bool, string, bool>("PlayerSync.Tweaks.SetTemporaryAppearanceFilters");
        _temporaryAppearanceFilters.RegisterFunc(SetTemporaryAppearanceFilters);
        _visibilityOverridesChanged = _pi.GetIpcProvider<object>("PlayerSync.Tweaks.VisibilityOverridesChanged");
        Mediator.Subscribe<VisibilityOverridesChangedMessage>(this, msg =>
        {
            if (_visibilityOverridesChanged?.SubscriptionCount > 0)
            {
                _ = _dalamudUtil.RunOnFrameworkThread(NotifyVisibilityOverridesChanged);
            }
        });
        _tweaks.LoadedChanged += OnTweaksLoadedChanged;
    }

    private void UnregisterTweaksIpcs()
    {
        _tweaks.LoadedChanged -= OnTweaksLoadedChanged;
        _visibilityOverridesChanged = null;
        _temporaryAppearanceFilters?.UnregisterFunc();
        _temporaryAppearanceFilters = null;
    }

    private void NotifyVisibilityOverridesChanged()
    {
        if (!_tweaks.IsLoaded)
        {
            return;
        }

        try
        {
            _visibilityOverridesChanged?.SendMessage();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not notify PlayerSync Tweaks of changed visibility overrides");
        }
    }

    private bool SetTemporaryAppearanceFilters(ulong[] contentIds, bool includeDirectPairs, string reason)
    {
        if (contentIds == null || !_dalamudUtil.IsOnFrameworkThread || !_tweaks.IsLoaded
            || !string.Equals(_temporaryAppearanceFilters?.GetContext()?.SourcePlugin?.InternalName, IpcCallerTweaks.PluginName, StringComparison.Ordinal))
        {
            return false;
        }

        return _pairManager.SetTemporaryAppearanceFilters(contentIds, includeDirectPairs, reason);
    }

    private void OnTweaksLoadedChanged(bool loaded)
    {
        if (!loaded)
        {
            _pairManager.SetTemporaryAppearanceFilters([], false);
        }
    }
}
