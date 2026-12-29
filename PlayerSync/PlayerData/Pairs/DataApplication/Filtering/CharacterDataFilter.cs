using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;

namespace MareSynchronos.PlayerData.Pairs;

public partial struct CharacterDataFilter
{
    private Dictionary<ObjectKind, CharacterDataParts>? _objects;
    private List<Func<ObjectKind, FileReplacementData, bool>>? _files;
    private List<Func<ObjectKind, string, bool>>? _paths;

    private CharacterDataParts Excluded { get; set; }
    private CharacterDataFilterReason Reasons { get; set; }
    public CharacterDataFilterReason AppearanceReasons { get; private set; }
    public bool FiltersAppearance => Excludes(CharacterDataParts.Appearance);
    public bool FiltersAll => Excludes(CharacterDataParts.All);

    public readonly CharacterDataParts ExcludedFor(ObjectKind kind) => Excluded | (_objects?.GetValueOrDefault(kind) ?? CharacterDataParts.None);

    public void Exclude(CharacterDataParts parts, CharacterDataFilterReason reason)
    {
        Excluded |= parts;
        Reasons |= reason;
        if ((parts & CharacterDataParts.Appearance) == CharacterDataParts.Appearance)
        {
            AppearanceReasons |= reason;
        }
    }

    public readonly CharacterData Apply(CharacterData source)
    {
        if (Reasons == CharacterDataFilterReason.None)
        {
            return source;
        }

        if (Excludes(CharacterDataParts.All))
        {
            return new();
        }

        var files = FilterFiles(source.FileReplacements);
        if (Excluded == CharacterDataParts.None && _objects == null && files == source.FileReplacements)
        {
            return source;
        }

        var player = ExcludedFor(ObjectKind.Player);

        return new()
        {
            FileReplacements = files,
            ManipulationData = player.HasFlag(CharacterDataParts.Manipulation) ? string.Empty : source.ManipulationData,
            GlamourerData = FilterObjects(source.GlamourerData, CharacterDataParts.Glamourer),
            CustomizePlusData = FilterObjects(source.CustomizePlusData, CharacterDataParts.CustomizePlus),
            HeelsData = player.HasFlag(CharacterDataParts.Heels) ? string.Empty : source.HeelsData,
            HonorificData = player.HasFlag(CharacterDataParts.Honorific) ? string.Empty : source.HonorificData,
            MoodlesData = player.HasFlag(CharacterDataParts.Moodles) ? string.Empty : source.MoodlesData,
            LociData = FilterObjects(source.LociData, CharacterDataParts.Loci),
            PetNamesData = player.HasFlag(CharacterDataParts.PetNames) ? string.Empty : source.PetNamesData
        };
    }

    private readonly bool Excludes(CharacterDataParts parts) => (Excluded & parts) == parts;

    private void Exclude(CharacterDataParts parts, ObjectKind kind, CharacterDataFilterReason reason)
    {
        _objects ??= [];
        _objects[kind] = _objects.GetValueOrDefault(kind) | parts;
        Reasons |= reason;
    }

    private void ExcludeFiles(Func<ObjectKind, FileReplacementData, bool> predicate, CharacterDataFilterReason reason)
    {
        _files ??= [];
        _files.Add(predicate);
        Reasons |= reason;
    }

    private void ExcludeGamePaths(Func<ObjectKind, string, bool> predicate, CharacterDataFilterReason reason)
    {
        _paths ??= [];
        _paths.Add(predicate);
        Reasons |= reason;
    }

    private readonly Dictionary<ObjectKind, string> FilterObjects(Dictionary<ObjectKind, string> source, CharacterDataParts part)
    {
        if (Excludes(part))
        {
            return [];
        }

        Dictionary<ObjectKind, string>? filtered = null;
        if (_objects != null)
        {
            foreach (var (kind, parts) in _objects)
            {
                if ((parts & part) != CharacterDataParts.None && source.ContainsKey(kind))
                {
                    filtered ??= new(source);
                    filtered.Remove(kind);
                }
            }
        }

        return filtered ?? source;
    }

    private readonly Dictionary<ObjectKind, List<FileReplacementData>> FilterFiles(Dictionary<ObjectKind, List<FileReplacementData>> source)
    {
        if (Excludes(CharacterDataParts.FileReplacements))
        {
            return [];
        }

        Dictionary<ObjectKind, List<FileReplacementData>>? result = null;
        foreach (var (kind, files) in source)
        {
            if (files.Count == 0)
            {
                continue;
            }

            if (ExcludedFor(kind).HasFlag(CharacterDataParts.FileReplacements))
            {
                result ??= new(source);
                result[kind] = [];

                continue;
            }

            if (_files == null && _paths == null)
            {
                continue;
            }

            List<FileReplacementData>? retained = null;
            for (int i = 0; i < files.Count; i++)
            {
                var file = FilterFile(kind, files[i]);
                if (retained == null && file != files[i])
                {
                    retained = files.GetRange(0, i);
                }

                if (file != null)
                {
                    retained?.Add(file);
                }
            }

            if (retained != null)
            {
                result ??= new(source);
                result[kind] = retained;
            }
        }

        return result ?? source;
    }

    private readonly FileReplacementData? FilterFile(ObjectKind kind, FileReplacementData file)
    {
        if (Matches(_files, kind, file))
        {
            return null;
        }

        if (_paths == null)
        {
            return file;
        }

        var paths = file.GamePaths;
        int kept = 0;
        string[]? remaining = null;
        foreach (var path in paths)
        {
            if (Matches(_paths, kind, path))
            {
                if (remaining == null && paths.Length > 1)
                {
                    remaining = new string[paths.Length - 1];
                    Array.Copy(paths, remaining, kept);
                }

                continue;
            }

            if (remaining != null)
            {
                remaining[kept] = path;
            }

            kept++;
        }

        if (kept == paths.Length)
        {
            return file;
        }

        if (kept == 0)
        {
            return null;
        }

        Array.Resize(ref remaining, kept);

        return new() { Hash = file.Hash, FileSwapPath = file.FileSwapPath, GamePaths = remaining };
    }

    private static bool Matches<T>(List<Func<ObjectKind, T, bool>>? predicates, ObjectKind kind, T value)
    {
        if (predicates != null)
        {
            foreach (var predicate in predicates)
            {
                if (predicate(kind, value))
                {
                    return true;
                }
            }
        }

        return false;
    }
}