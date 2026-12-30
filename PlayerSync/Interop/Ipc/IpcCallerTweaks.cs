using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.UI.Components;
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
    private readonly Lock _refreshLock = new();
    private int _pending;
    private volatile bool _installed;
    private volatile bool _loaded;
    private volatile bool _hasConfigUi;
    private volatile bool _disposed;

    public IpcCallerTweaks(ILogger<IpcCallerTweaks> logger, IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        _logger = logger;
        _pi = pluginInterface;
        _framework = framework;
        _pi.ActivePluginsChanged += OnActivePluginsChanged;
        Refresh();
    }

    public bool IsInstalled => _installed;
    public bool IsLoaded => _loaded && !_disposed;
    public bool HasConfigUi => _hasConfigUi;
    public event Action<bool>? LoadedChanged;

    internal delegate ResourcePlan PrepareResources(string uid, Guid collection, IEnumerable<string> gamePaths, IReadOnlyDictionary<string, string> mappings, HashSet<string>? excluded, HashSet<string>? changed);
    internal readonly record struct ResourcePlan(HashSet<string>? Swaps, Func<ushort, nint, ulong, bool, bool>? Apply);
    internal sealed record ResourceHandler(PrepareResources Prepare, Action<Guid> Release);
    internal sealed record PairAction(FontAwesomeIcon Icon, string Label, string Clear, string Reset, string Tooltip, string SelectedUid, Pair? SelectedPair, Action<Pair?> OnClick)
    {
        private string? _lastName;
        private string? _resetLabel;

        public string LabelFor(string uid) => string.Equals(uid, SelectedUid, StringComparison.Ordinal) ? Clear : Label;

        public string GetResetLabel()
        {
            if (SelectedUid.Length == 0)
            {
                return Reset;
            }

            var name = SelectedPair?.PlayerName;
            if (_resetLabel == null || !string.Equals(_lastName, name, StringComparison.Ordinal))
            {
                _lastName = name;
                _resetLabel = $"{Reset} ({(string.IsNullOrWhiteSpace(name) ? SelectedUid : name)})";
            }

            return _resetLabel;
        }
    }

    internal volatile ResourceHandler? Resources;
    internal volatile PairAction? MenuAction;
    internal PairRowOverrides PairRows { get; } = new();

    internal void InvokePairAction(PairAction action, Pair? pair)
    {
        if (IsLoaded && ReferenceEquals(MenuAction, action))
        {
            try
            {
                action.OnClick(pair);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not invoke PlayerSync Tweaks pair action");
            }
        }
    }

    internal void ClickRowItem(string uid, PairRowItem item)
    {
        if (IsLoaded && item.ClickIndex is { } index && PairRows.ByUid.TryGetValue(uid, out var row))
        {
            if (!ReferenceEquals(item, row.SoundActivity) && !ReferenceEquals(item, row.VfxActivity) && !Array.Exists(row.Additional, button => ReferenceEquals(button, item)))
            {
                return;
            }

            try
            {
                row.OnClick(index, uid);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not invoke PlayerSync Tweaks row action");
            }
        }
    }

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
            _ = _framework.RunOnTick(() => Task.Run(RefreshState), delayTicks: 1);
        }
    }

    private void RefreshState()
    {
        lock (_refreshLock)
        {
            var changes = Interlocked.Exchange(ref _pending, 0);
            if (_disposed)
            {
                return;
            }

            var plugin = FindPlugin();
            if (_disposed)
            {
                return;
            }

            _installed = plugin != null;
            if (IsLoaded && (changes & UnloadPending) != 0)
            {
                _hasConfigUi = false;
                SetLoaded(false);
            }

            bool loaded = !_disposed && plugin?.IsLoaded == true;
            _hasConfigUi = loaded && plugin?.HasConfigUi == true;
            if (loaded != IsLoaded)
            {
                SetLoaded(loaded);
            }
        }
    }

    private void SetLoaded(bool loaded)
    {
        _loaded = loaded;
        LoadedChanged?.Invoke(loaded);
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

    public async Task OpenSettings(bool openInstaller)
    {
        if (_disposed)
        {
            return;
        }

        var plugin = await Task.Run(FindPlugin).ConfigureAwait(false);
        await _framework.RunOnFrameworkThread(() =>
        {
            if (_disposed)
            {
                return;
            }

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
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _disposed = true;
        _pi.ActivePluginsChanged -= OnActivePluginsChanged;
        LoadedChanged = null;
        _installed = false;
        _loaded = false;
        _hasConfigUi = false;
    }
}