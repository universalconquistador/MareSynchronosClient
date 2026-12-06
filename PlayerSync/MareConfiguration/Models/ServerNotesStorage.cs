namespace MareSynchronos.MareConfiguration.Models;

public class ServerNotesStorage
{
    public Dictionary<string, string> GidServerComments { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> UidServerComments { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> UidServerProfileNotes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, PauseReason> PausedUids { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PauseNotes { get; set; } = new(StringComparer.Ordinal);
    public List<string> PairingBlacklistUids { get; set; } = new();
    public Dictionary<string, string> PendingRequests { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> PendingPausedPairs { get; set; } = new (StringComparer.Ordinal);
}