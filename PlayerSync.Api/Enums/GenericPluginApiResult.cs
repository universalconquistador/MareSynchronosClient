namespace PlayerSync.Api;

/// <summary>Result codes returned by the custom state and message send methods.</summary>
public enum GenericPluginApiResult
{
    /// <summary>PlayerSync accepted the send.</summary>
    Success = 0,

    /// <summary>The registration, data or recipients were invalid or unavailable.</summary>
    BadRequest = 1,

    /// <summary>The server reported a failure.</summary>
    ServerError = 2,

    /// <summary>The rate limit prevented this send.</summary>
    RateLimited = 3,

    /// <summary>The operation could not complete.</summary>
    UnknownError = 4,
}