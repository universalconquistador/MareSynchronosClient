namespace PlayerSync.Api;

/// <summary>The IPC revision, independent of the NuGet package version.</summary>
/// <param name="Major">Increases for breaking changes.</param>
/// <param name="Minor">Increases for compatible additions.</param>
public readonly record struct ApiRevision(int Major, int Minor)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Major}.{Minor}";
}
