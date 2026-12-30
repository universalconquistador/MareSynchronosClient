namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private bool _tweaksHovered;

    private (bool Muted, string Tooltip) GetTweaksButton(bool hovered)
    {
        var tweaks = _ipcManager.Tweaks;
        // installing or removing a disabled plugin can leave the active list unchanged
        if (hovered && !_tweaksHovered && !tweaks.HasConfigUi)
        {
            tweaks.Refresh();
        }
        _tweaksHovered = hovered;

        return tweaks switch
        {
            { IsInstalled: false } => (true, "PlayerSync Tweaks is not installed.\nCtrl+Click to find it in the Dalamud plugin installer."),
            { IsLoaded: false } => (true, "PlayerSync Tweaks is installed but isn't running.\nCtrl+Click to find it in Installed Plugins and enable it."),
            { HasConfigUi: false } => (true, "PlayerSync Tweaks is loaded but its settings are unavailable."),
            _ => (false, "Click to open PlayerSync Tweaks settings.")
        };
    }
}