using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerCharacterSelect : IIpcCaller
{
    private readonly ILogger<IpcCallerCharacterSelect> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICallGateSubscriber<string?> _getSyncedName;

    public IpcCallerCharacterSelect(ILogger<IpcCallerCharacterSelect> logger, IDalamudPluginInterface pluginInterface)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _getSyncedName = pluginInterface.GetIpcSubscriber<string?>("CharacterSelect.GetSyncedName");
        CheckAPI();
    }

    public bool APIAvailable { get; private set; }
    public string Description => "Shares your CharacterSelect+ name with other players.";
    public string RepoUrl => "https://raw.githubusercontent.com/IcarusXIV/Character-Select-/master/CharacterSelectPlugin/repo.json";

    public bool IsInstalled => _getSyncedName.HasFunction || _pluginInterface.InstalledPlugins.Any(plugin => string.Equals(plugin.InternalName, "CharacterSelectPlugin", StringComparison.OrdinalIgnoreCase));

    public void CheckAPI()
    {
        APIAvailable = _getSyncedName.HasFunction;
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

    public void Dispose()
    {
    }
}
