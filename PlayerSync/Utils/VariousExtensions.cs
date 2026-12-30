using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using FileReplacementDataComparer = MareSynchronos.PlayerData.Data.FileReplacementDataComparer;
using MareSynchronos.PlayerData.Pairs;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace MareSynchronos.Utils;

public static class VariousExtensions
{
    public static string ToByteString(this int bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static string ToByteString(this long bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static bool TrySetEnabled<T>(this Hook<T>? hook, bool enabled, ILogger logger) where T : Delegate
    {
        if (hook == null || hook.IsDisposed)
        {
            return false;
        }

        try
        {
            if (enabled)
            {
                hook.Enable();
            }
            else
            {
                hook.Disable();
            }

            return hook.IsEnabled == enabled;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not set {hook} to enabled: {enabled}.", typeof(T).Name, enabled);

            return false;
        }
    }

    public static void CancelDispose(this CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // swallow it
        }
    }

    public static CancellationTokenSource CancelRecreate(this CancellationTokenSource? cts)
    {
        cts?.CancelDispose();
        return new CancellationTokenSource();
    }

    public static Dictionary<ObjectKind, HashSet<PlayerChanges>> CheckUpdatedData(this CharacterData newData, Guid applicationBase,
        CharacterData? oldData, ILogger logger, PairHandler cachedPlayer, bool forceApplyCustomization, bool forceApplyMods, bool useExperimentalRedraw, bool incrementalPlayer = false)
    {
        oldData ??= new CharacterData();

        var objectKinds = Enum.GetValues<ObjectKind>();
        var charaDataToUpdate = new Dictionary<ObjectKind, HashSet<PlayerChanges>>(objectKinds.Length);

        foreach (var objectKind in objectKinds)
        {
            var changes = new HashSet<PlayerChanges>();

            oldData.FileReplacements.TryGetValue(objectKind, out var existingFileReplacements);
            newData.FileReplacements.TryGetValue(objectKind, out var newFileReplacements);
            oldData.GlamourerData.TryGetValue(objectKind, out var existingGlamourerData);
            newData.GlamourerData.TryGetValue(objectKind, out var newGlamourerData);

            if (incrementalPlayer && objectKind == ObjectKind.Player)
            {
                existingFileReplacements ??= [];
                newFileReplacements ??= [];
            }

            var hasNewButNotOldFileReplacements = newFileReplacements != null && existingFileReplacements == null;
            var hasOldButNotNewFileReplacements = existingFileReplacements != null && newFileReplacements == null;
            var hasNewButNotOldGlamourerData = newGlamourerData != null && existingGlamourerData == null;
            var hasOldButNotNewGlamourerData = existingGlamourerData != null && newGlamourerData == null;

            if (hasNewButNotOldFileReplacements || hasOldButNotNewFileReplacements || hasNewButNotOldGlamourerData || hasOldButNotNewGlamourerData)
            {
                logger.LogTrace("[REDRAW] [BASE-{appBase}] Updating {object}/{kind} (Some new data arrived: newButNotOldFiles: {hasNewButNotOldFileReplacements},"
                        + " oldButNotNewFiles: {hasOldButNotNewFileReplacements}, newButNotOldGlam: {hasNewButNotOldGlamourerData},"
                        + " oldButNotNewGlam: {hasOldButNotNewGlamourerData}) => {change}, {change2}",
                        applicationBase, cachedPlayer, objectKind, hasNewButNotOldFileReplacements, hasOldButNotNewFileReplacements,
                        hasNewButNotOldGlamourerData, hasOldButNotNewGlamourerData, PlayerChanges.ModFiles, PlayerChanges.Glamourer);

                changes.Add(PlayerChanges.ModFiles);
                changes.Add(PlayerChanges.Glamourer);
                changes.Add(PlayerChanges.ForcedRedraw);
            }
            else
            {
                if (existingFileReplacements != null && newFileReplacements != null && (forceApplyMods || existingFileReplacements != newFileReplacements && !(useExperimentalRedraw
                    ? FileReplacementDataComparer.SameFiles(existingFileReplacements, newFileReplacements) : existingFileReplacements.SequenceEqual(newFileReplacements, LegacyFileComparer))))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (FileReplacements not equal) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModFiles);

                    changes.Add(PlayerChanges.ModFiles);
                    logger.LogTrace("[REDRAW] file decision app: {app} kind: {kind} forceMods: {force} nonPlayer: {nonPlayer}",
                        applicationBase, objectKind, forceApplyMods, objectKind != ObjectKind.Player);

                    if (forceApplyMods || objectKind != ObjectKind.Player)
                    {
                        changes.Add(PlayerChanges.ForcedRedraw);
                    }
                    else if (!useExperimentalRedraw)
                    {
                        if (LegacyRedrawFilesChanged(existingFileReplacements, newFileReplacements))
                        {
                            changes.Add(PlayerChanges.ForcedRedraw);
                        }
                    }
                    else if (!incrementalPlayer)
                    {
                        var previous = existingFileReplacements.Where(RequiresRedraw).ToHashSet(FileReplacementDataComparer.Instance);
                        if (!previous.SetEquals(newFileReplacements.Where(RequiresRedraw)))
                        {
                            logger.LogTrace("[REDRAW] app: {app} actor: {actor} changed face, hair, tail or transient files", applicationBase, cachedPlayer);
                            changes.Add(PlayerChanges.ForcedRedraw);
                        }
                    }
                }

                if (existingGlamourerData != null && newGlamourerData != null && (!string.Equals(existingGlamourerData, newGlamourerData, StringComparison.Ordinal) || forceApplyCustomization))
                {
                    logger.LogTrace("[REDRAW] [BASE-{appBase}] Updating {object}/{kind} (Glamourer different) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Glamourer);

                    changes.Add(PlayerChanges.Glamourer);
                }
            }

            oldData.CustomizePlusData.TryGetValue(objectKind, out var oldCustomizePlusData);
            newData.CustomizePlusData.TryGetValue(objectKind, out var newCustomizePlusData);
            oldCustomizePlusData ??= string.Empty;
            newCustomizePlusData ??= string.Empty;

            if (!string.Equals(oldCustomizePlusData, newCustomizePlusData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newCustomizePlusData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff customize data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Customize);

                changes.Add(PlayerChanges.Customize);
            }

            var oldLociData = oldData.LociData.GetValueOrDefault(objectKind, string.Empty);
            var newLociData = newData.LociData.GetValueOrDefault(objectKind, string.Empty);
            if (!string.Equals(oldLociData, newLociData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newLociData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff loci data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Loci);
                changes.Add(PlayerChanges.Loci);
            }
            if (objectKind == ObjectKind.Player)
            {
                if (!string.Equals(oldData.ManipulationData, newData.ManipulationData, StringComparison.Ordinal) || forceApplyMods)
                {
                    changes.Add(PlayerChanges.ModManip);
                    if (!incrementalPlayer)
                    {
                        changes.Add(PlayerChanges.ForcedRedraw);
                    }
                }

                if (!string.Equals(oldData.HeelsData, newData.HeelsData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HeelsData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff heels data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Heels);

                    changes.Add(PlayerChanges.Heels);
                }

                if (!string.Equals(oldData.HonorificData, newData.HonorificData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HonorificData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff honorific data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Honorific);

                    changes.Add(PlayerChanges.Honorific);
                }

                if (!string.Equals(oldData.MoodlesData, newData.MoodlesData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.MoodlesData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff moodles data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Moodles);

                    changes.Add(PlayerChanges.Moodles);
                }

                if (!string.Equals(oldData.PetNamesData, newData.PetNamesData, StringComparison.Ordinal) || (forceApplyCustomization && !string.IsNullOrEmpty(newData.PetNamesData)))
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff petnames data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.PetNames);

                    changes.Add(PlayerChanges.PetNames);
                }
            }

            if (changes.Count > 0)
            {
                charaDataToUpdate.Add(objectKind, changes.OrderByDescending(p => (int)p).ToHashSet());
            }
        }

        return charaDataToUpdate;

        static bool RequiresRedraw(FileReplacementData replacement)
        {
            return replacement.GamePaths.Any(path =>
                path.Contains("/face/", StringComparison.OrdinalIgnoreCase) || path.Contains("/hair/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/tail/", StringComparison.OrdinalIgnoreCase)
                || !(Interop.PairMetadataRedraw.IsAppearanceResource(path) || path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)));
        }
    }

    // The original comparison preserves replacement order, including the order of distinct paths within a replacement
    private static readonly IEqualityComparer<FileReplacementData> LegacyFileComparer = EqualityComparer<FileReplacementData>.Create(
        (left, right) => left != null && right != null && string.Equals(left.Hash, right.Hash, StringComparison.Ordinal)
            && string.Equals(left.FileSwapPath, right.FileSwapPath, StringComparison.Ordinal)
            && left.GamePaths.Distinct(StringComparer.Ordinal).SequenceEqual(right.GamePaths.Distinct(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase));

    private static bool LegacyRedrawFilesChanged(List<FileReplacementData> previous, List<FileReplacementData> current)
    {
        static FileReplacementData[] Sort(List<FileReplacementData> files)
        {
            return files.OrderBy(file => string.IsNullOrEmpty(file.Hash) ? file.FileSwapPath : file.Hash, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var before = Sort(previous);
        var after = Sort(current);
        bool Changed(Func<string, bool> matches)
        {
            return !before.Where(file => file.GamePaths.Any(matches)).SequenceEqual(after.Where(file => file.GamePaths.Any(matches)), LegacyFileComparer);
        }

        return Changed(path => path.Contains("/face/", StringComparison.OrdinalIgnoreCase)) || Changed(path => path.Contains("/hair/", StringComparison.OrdinalIgnoreCase))
            || Changed(path => path.Contains("/tail/", StringComparison.OrdinalIgnoreCase))
            || Changed(path => !path.EndsWith("mdl", StringComparison.CurrentCulture) && !path.EndsWith("tex", StringComparison.CurrentCulture)
                && !path.EndsWith("mtrl", StringComparison.CurrentCulture));
    }

    public static T DeepClone<T>(this T obj)
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(obj))!;
    }

    public static unsafe int? ObjectTableIndex(this IGameObject? gameObject)
    {
        if (gameObject == null || gameObject.Address == IntPtr.Zero)
        {
            return null;
        }

        return ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address)->ObjectIndex;
    }
}