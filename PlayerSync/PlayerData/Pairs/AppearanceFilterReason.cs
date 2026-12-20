namespace MareSynchronos.PlayerData.Pairs;

[Flags]
public enum AppearanceFilterReason
{
    None = 0,
    Adaptive = 1,
    Threshold = 2,
    ModFiltering = 4,
}
