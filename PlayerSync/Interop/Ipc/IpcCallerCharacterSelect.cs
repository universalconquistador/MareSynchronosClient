using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerCharacterSelect : IIpcCaller
{
    private const string PluginName = "CharacterSelectPlugin";
    private readonly ILogger<IpcCallerCharacterSelect> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly ICallGateSubscriber<string?> _getSyncedName;

    public IpcCallerCharacterSelect(ILogger<IpcCallerCharacterSelect> logger, IDalamudPluginInterface pluginInterface)
    {
        _logger = logger;
        _pi = pluginInterface;
        _getSyncedName = pluginInterface.GetIpcSubscriber<string?>("CharacterSelect.GetSyncedName");
        _pi.ActivePluginsChanged += OnActivePluginsChanged;
        CheckAPI();
    }

    public bool APIAvailable { get; private set; }
    public string Description => "Shares your CharacterSelect+ name with other players.";
    public string RepoUrl => "https://raw.githubusercontent.com/IcarusXIV/Character-Select-/master/CharacterSelectPlugin/repo.json";

    public void CheckAPI()
    {
        APIAvailable = _getSyncedName.HasFunction && IIpcCaller.IsPluginLoaded(_pi, PluginName);
    }

    public string? GetSyncedName()
    {
        try
        {
            return _getSyncedName.InvokeFunc()?.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not get the CharacterSelect+ synced name.");
            return null;
        }
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (IIpcCaller.IsPluginChange(_pi, args, PluginName))
        {
            CheckAPI();
        }
    }

    public void Dispose()
    {
        _pi.ActivePluginsChanged -= OnActivePluginsChanged;
    }
}
