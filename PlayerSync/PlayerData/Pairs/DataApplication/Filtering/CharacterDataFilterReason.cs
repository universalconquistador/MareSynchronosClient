namespace MareSynchronos.PlayerData.Pairs;

[Flags]
public enum CharacterDataFilterReason
{
    None = 0,
    Ipc = 1,
    Threshold = 2,
    ModFiltering = 4,
    Adaptive = 8,
    Manual = 16,
    Permissions = 32,
    Global = 64,
    ZoneSync = 128
}
