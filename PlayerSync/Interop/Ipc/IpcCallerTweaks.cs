using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using MareSynchronos.PlayerData.Pairs;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

// TODO: refactor this into IIpcCaller and implement for other plugins

public sealed class IpcCallerTweaks : IDisposable
{
    internal const string PluginName = "PlayerSyncTweaks";
    private const int RefreshPending = 1;
    private const int UnloadPending = 2;
    private readonly IDalamudPluginInterface _pi;
    private readonly IFramework _framework;
    private readonly ILogger<IpcCallerTweaks> _logger;
    private readonly Lazy<PairManager> _pairManager;
    private ICallGateSubscriber<ulong[], object>? _setDirectPairs;
    private HashSet<ulong> _directPairs = [];
    private HashSet<ulong>? _sentDirectPairs;
    private int _pending;
    private volatile bool _disposed;

    public IpcCallerTweaks(ILogger<IpcCallerTweaks> logger, IDalamudPluginInterface pluginInterface, IFramework framework, Lazy<PairManager> pairManager)
    {
        _logger = logger;
        _pi = pluginInterface;
        _framework = framework;
        _pairManager = pairManager;
        _pi.ActivePluginsChanged += OnActivePluginsChanged;
        Refresh();
    }

    public bool IsInstalled { get; private set; }
    public bool IsLoaded { get; private set; }
    public bool HasConfigUi { get; private set; }
    public event Action<bool>? LoadedChanged;

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (IIpcCaller.IsPluginChange(_pi, args, PluginName))
        {
            QueueRefresh(args.Kind == PluginListInvalidationKind.Unloaded ? UnloadPending : RefreshPending);
        }
    }

    public void Refresh() => QueueRefresh(RefreshPending);

    private void QueueRefresh(int change)
    {
        if (!_disposed && Interlocked.Or(ref _pending, change) == 0)
        {
            _ = _framework.RunOnTick(RefreshOnFramework, delayTicks: 1);
        }
    }

    private void RefreshOnFramework()
    {
        var changes = Interlocked.Exchange(ref _pending, 0);
        if (_disposed)
        {
            return;
        }

        var plugin = FindPlugin();
        IsInstalled = plugin != null;

        // a reload can finish before the next framework tick
        if (IsLoaded && (changes & UnloadPending) != 0)
        {
            HasConfigUi = false;
            SetLoaded(false);
        }

        bool loaded = !_disposed && plugin?.IsLoaded == true;
        HasConfigUi = loaded && plugin?.HasConfigUi == true;
        if (loaded != IsLoaded)
        {
            SetLoaded(loaded);
        }
    }

    private void SetLoaded(bool loaded)
    {
        IsLoaded = loaded;
        _setDirectPairs = loaded ? _pi.GetIpcSubscriber<ulong[], object>($"{PluginName}.SetDirectPairs") : null;
        _sentDirectPairs = null;
        LoadedChanged?.Invoke(loaded);
    }

    internal void UpdateDirectPairs()
    {
        if (_disposed || _setDirectPairs?.HasAction != true)
        {
            return;
        }

        try
        {
            _pairManager.Value.GetVisibleDirectPairs(_directPairs);
            if (_sentDirectPairs != null && _sentDirectPairs.SetEquals(_directPairs))
            {
                return;
            }

            _setDirectPairs.InvokeAction(_directPairs.ToArray());
            (_directPairs, _sentDirectPairs) = (_sentDirectPairs ?? [], _directPairs);
        }
        catch (Exception ex)
        {
            _sentDirectPairs = null;
            _logger.LogDebug(ex, "Could not update direct pairs in PlayerSync Tweaks");
        }
    }

    private IExposedPlugin? FindPlugin()
    {
        IExposedPlugin? installed = null;
        foreach (var plugin in _pi.InstalledPlugins)
        {
            if (!string.Equals(plugin.InternalName, PluginName, StringComparison.Ordinal))
            {
                continue;
            }

            if (plugin.IsLoaded)
            {
                return plugin;
            }

            installed = plugin;
        }

        return installed;
    }

    public void OpenSettings(bool openInstaller)
    {
        if (_disposed)
        {
            return;
        }

        var plugin = FindPlugin();
        if (plugin is { IsLoaded: true, HasConfigUi: true })
        {
            try
            {
                plugin.OpenConfigUi();
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogDebug(ex, "PlayerSync Tweaks settings are no longer available");
                Refresh();
            }
        }
        else if (openInstaller && plugin?.IsLoaded != true)
        {
            _pi.OpenPluginInstallerTo(plugin == null ? PluginInstallerOpenKind.AllPlugins : PluginInstallerOpenKind.InstalledPlugins, "PlayerSync Tweaks");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pi.ActivePluginsChanged -= OnActivePluginsChanged;
        _setDirectPairs = null;
        LoadedChanged = null;
        IsInstalled = false;
        IsLoaded = false;
        HasConfigUi = false;
    }
}