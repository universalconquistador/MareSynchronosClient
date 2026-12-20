namespace PlayerSync.Api;

/// <summary>Appearance filter requested through IPC.</summary>
public enum PairFilterType
{
    /// <summary>Remove the IPC filter and let the normal settings determine the appearance.</summary>
    None = 0,

    /// <summary>Filter the pair's mods.</summary>
    ModFiltering = 1,

    /// <summary>Apply the adaptive pair visibility filter.</summary>
    Adaptive = 2,
}