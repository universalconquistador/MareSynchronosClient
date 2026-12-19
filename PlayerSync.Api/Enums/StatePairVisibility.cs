namespace PlayerSync.Api;

/// <summary>Selects the pairs that can exchange this state.</summary>
public enum StatePairVisibility
{
    /// <summary>Mutual direct pairs.</summary>
    DirectPairsOnly = 0,

    /// <summary>Mutual direct pairs and pairs sharing a non-ZoneSync group.</summary>
    AllPairsExceptZoneSyncOnly = 1,

    /// <summary>All eligible pairs, including ZoneSync pairs.</summary>
    Everyone = 2,
}