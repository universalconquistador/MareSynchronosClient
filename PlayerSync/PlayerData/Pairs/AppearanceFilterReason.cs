namespace MareSynchronos.PlayerData.Pairs;

[Flags]
public enum AppearanceFilterReason
{
    None = 0,
    Ipc = 1,
    Threshold = 2,
    ModFiltering = 4,
    Temporary = 8,
}
