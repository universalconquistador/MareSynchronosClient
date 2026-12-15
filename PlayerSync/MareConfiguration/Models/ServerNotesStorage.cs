using MareSynchronos.Interop.Ipc.Enums;
using System.Collections.Concurrent;

namespace MareSynchronos.MareConfiguration.Models;

public class ServerNotesStorage
{
    private ConcurrentDictionary<string, string> _overrideDisplayNames = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> GidServerComments { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> UidServerComments { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> UidServerProfileNotes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, PauseReason> PausedUids { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PauseNotes { get; set; } = new(StringComparer.Ordinal);
    public List<string> PairingBlacklistUids { get; set; } = new();
    public ConcurrentDictionary<string, PairFilterType> IpcPairFilters { get; set; } = new(StringComparer.Ordinal);
    public List<string> UIDsToOverrideFilter { get; set; } = new();
    public List<string> UIDsToOverrideVisibility { get; set; } = new();
    public List<string> UIDsToOverride { get; set; } = new();
    public List<string> UIDsToIgnore { get; set; } = new();
    public List<string> UIDsToIgnoreForHeightPausing { get; set; } = new();
    public ConcurrentDictionary<string, string> OverrideDisplayNames
    {
        get => _overrideDisplayNames;
        set => _overrideDisplayNames = new(value ?? [], StringComparer.OrdinalIgnoreCase);
    }
    public Dictionary<string, string> PendingRequests { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> PendingPausedPairs { get; set; } = new (StringComparer.Ordinal);
}