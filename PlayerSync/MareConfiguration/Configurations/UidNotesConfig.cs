using MareSynchronos.MareConfiguration.Models;
using System.Collections.Concurrent;

namespace MareSynchronos.MareConfiguration.Configurations;

public class UidNotesConfig : IMareConfiguration
{
    public ConcurrentDictionary<string, ServerNotesStorage> ServerNotes { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, OnlineDirectPairAccess> OnlineDirectPairAccess { get; set; } = new(StringComparer.Ordinal);
    public int Version { get; set; } = 0;
}
