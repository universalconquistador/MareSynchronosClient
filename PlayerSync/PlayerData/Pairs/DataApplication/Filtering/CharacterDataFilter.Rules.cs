using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration.Configurations;
using PlayerSync.Api;

namespace MareSynchronos.PlayerData.Pairs;

public partial struct CharacterDataFilter
{
    // teleport and return share the cast effect
    private static readonly HashSet<string> _teleportPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "chara/action/normal/telepo.tmb",
        "chara/action/normal/dejon.tmb",
        "vfx/common/eff/cmpp_djcas0c.avfx",
        "vfx/common/eff/pop_dejo1t0c.avfx",
        "vfx/common/eff/pop_dejo1t1c.avfx",
        "vfx/common/eff/pop_tlep1t0h.avfx",
        "vfx/common/eff/pop_tlep1t1h.avfx"
    };

    public static bool HasModdedTeleports(CharacterData? data) => data != null && data.FileReplacements.Values.Any(files => files.Exists(file => Array.Exists(file.GamePaths, IsTeleportPath)));

    public static CharacterDataFilter Create(Pair pair, MareConfig config, ZoneSyncConfig zone, AppearanceLoadMode mode, PairFilterType ipcFilter)
    {
        CharacterDataFilter filter = new();
        if (mode != AppearanceLoadMode.Once && pair.ShouldFilterMods(ipcFilter))
        {
            filter.Exclude(CharacterDataParts.All, CharacterDataFilterReason.ModFiltering);
        }

        if (ipcFilter == PairFilterType.Adaptive)
        {
            filter.Exclude(CharacterDataParts.Appearance, CharacterDataFilterReason.Ipc);
        }

        if (pair.IsManuallyFiltered)
        {
            filter.Exclude(CharacterDataParts.Appearance, CharacterDataFilterReason.Manual);
        }

        if (!filter.FiltersAppearance)
        {
            filter.AddFileRules(pair, config, zone);
        }

        return filter;
    }

    public HashSet<string> ExcludeExtension(string extension)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ExcludeGamePaths((kind, path) =>
        {
            if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (kind == ObjectKind.Player)
            {
                excluded.Add(path);
            }

            return true;
        }, CharacterDataFilterReason.Ipc);

        return excluded;
    }

    private static bool IsTeleportPath(string path) => _teleportPaths.Contains(path.Replace('\\', '/'));

    private void AddFileRules(Pair pair, MareConfig config, ZoneSyncConfig zone)
    {
        var permissions = pair.UserPair.OwnPermissions | pair.UserPair.OtherPermissions;
        bool global = !pair.BypassesModFiltering;
        bool zoneOnly = pair.IsZoneSyncOnlyPair;
        var sounds = GetReasons(permissions.IsDisableSounds(), global && config.FilterSounds, zoneOnly && zone.ZoneSyncFilterSounds);
        var animations = GetReasons(permissions.IsDisableAnimations(), global && config.FilterAnimations, zoneOnly && zone.ZoneSyncFilterAnimations);
        var vfx = GetReasons(permissions.IsDisableVFX(), global && config.FilterVfx, zoneOnly && zone.ZoneSyncFilterVfx);
        if (sounds != CharacterDataFilterReason.None)
        {
            ExcludeFiles(IsSound, sounds);
        }

        if (animations != CharacterDataFilterReason.None)
        {
            ExcludeFiles(IsAnimation, animations);
        }

        if (vfx != CharacterDataFilterReason.None)
        {
            ExcludeFiles(IsVfx, vfx);
        }

        if (!global)
        {
            return;
        }

        if (config.FilterModdedTeleports)
        {
            ExcludeGamePaths((_, path) => IsTeleportPath(path), CharacterDataFilterReason.Global);
        }

        if (config.FilterMinionsAndMounts)
        {
            Exclude(CharacterDataParts.FileReplacements, ObjectKind.MinionOrMount, CharacterDataFilterReason.Global);
        }

        if (config.FilterPets)
        {
            Exclude(CharacterDataParts.FileReplacements, ObjectKind.Pet, CharacterDataFilterReason.Global);
            Exclude(CharacterDataParts.FileReplacements, ObjectKind.Companion, CharacterDataFilterReason.Global);
        }
    }

    private static CharacterDataFilterReason GetReasons(bool permission, bool global, bool zone)
    {
        return (permission ? CharacterDataFilterReason.Permissions : CharacterDataFilterReason.None)
            | (global ? CharacterDataFilterReason.Global : CharacterDataFilterReason.None)
            | (zone ? CharacterDataFilterReason.ZoneSync : CharacterDataFilterReason.None);
    }

    private static bool IsSound(ObjectKind kind, FileReplacementData file) => Array.Exists(file.GamePaths, path => path.EndsWith("scd", StringComparison.OrdinalIgnoreCase));

    private static bool IsAnimation(ObjectKind kind, FileReplacementData file)
    {
        return kind != ObjectKind.MinionOrMount && Array.Exists(file.GamePaths, path => path.EndsWith("tmb", StringComparison.OrdinalIgnoreCase) || path.EndsWith("pap", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsVfx(ObjectKind kind, FileReplacementData file)
    {
        return Array.Exists(file.GamePaths, path => path.EndsWith("atex", StringComparison.OrdinalIgnoreCase) || path.EndsWith("avfx", StringComparison.OrdinalIgnoreCase));
    }
}