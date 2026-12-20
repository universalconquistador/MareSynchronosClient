namespace PlayerSync.Api;

/// <summary>Identifies a PlayerSync override list.</summary>
public enum PairOverrideList
{
    /// <summary>Adaptive pair visibility.</summary>
    PairVisibility = 0,

    /// <summary>Mod filtering.</summary>
    ModFiltering = 1,

    /// <summary>Automatic texture compression.</summary>
    AutoTextureCompression = 2,

    /// <summary>Automatic threshold pausing.</summary>
    AutoThresholdPausing = 3,

    /// <summary>Automatic height pausing.</summary>
    AutoHeightPausing = 4,
}