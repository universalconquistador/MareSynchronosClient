using MareSynchronos.MareConfiguration.Models;
using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace MareSynchronos.MareConfiguration.Configurations;

public class ZoneSyncConfig : IMareConfiguration
{
    public int Version { get; set; } = 1;
    public bool EnableGroupZoneSyncJoining { get; set; } = false;
    public bool UserHasConfirmedWarning { get; set; } = false;
    public ZoneSyncFilter ZoneSyncFilter { get; set; } = ZoneSyncFilter.All;
    public bool EnableFieldSync { get; set; } = true;
    public bool EnableResidentialSync { get; set; } = true;
    public bool EnableTownSync { get; set; } = true;
    public bool EnableDungeonSync { get; set; } = true;
    public bool EnablePvpSync { get; set; } = true;
    public bool EnableFrontlineSync { get; set; } = true;
    public bool EnableRivalWingsSync { get; set; } = true;
    public bool EnableCrystallineConflictSync { get; set; } = true;
    public ImmutableHashSet<uint> DisabledTownIds { get; set; } = [];
    public ImmutableHashSet<uint> DisabledResidentialRegionIds { get; set; } = [];
    public ImmutableHashSet<uint> DisabledDataCenterIds { get; set; } = [];
    public ImmutableHashSet<uint> DisabledWorldIds { get; set; } = [];
    public ImmutableHashSet<uint> BlockedTerritoryIds { get; set; } = [];
    public int ZoneJoinDelayTime { get; set; } = 10;
    public int ZoneSyncPairLoadingDelaySeconds { get; set; }
    public ConcurrentDictionary<string, bool> ZoneSyncEnabledPerCharacter { get; set; } = new(StringComparer.Ordinal);
    public bool ZoneSyncFilterAnimations { get; set; } = false;
    public bool ZoneSyncFilterSounds { get; set; } = false;
    public bool ZoneSyncFilterVfx { get; set; } = false;
}
