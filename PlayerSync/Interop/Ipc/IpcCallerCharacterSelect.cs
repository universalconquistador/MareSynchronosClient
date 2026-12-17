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
    public string Description => "Character Select+ allows you to create, save, and instantly apply fully customized character profiles with the press of a button. Switch between your OCs effortlessly using /select CharacterName, applying Penumbra Collections, Glamourer Designs, Customize+ Profiles, and Honorific Titles in one command.\n\nWhile profile switching is its core purpose, Character Select+ includes additional features:\n• Advanced Mode – Create custom macro setups for deeper character customization.\n• Profile-Specific Designs – Use multiple outfits, styles, and looks per character.\n• Favorites & Sorting – Keep profiles organized by name, date, or importance.\n• Quick Swap Bar! \n• One-Click Macro Execution – Run predefined commands instantly when selecting a character.\n\nWhether you're roleplaying, gposing, or just love quick customization, Character Select+ makes switching between characters faster, easier, and seamless.\n";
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
