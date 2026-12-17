using MareSynchronos.API.Data;

namespace MareSynchronos.PlayerData.Data;

public sealed class FileReplacementDataComparer : IEqualityComparer<FileReplacementData>
{
    public static FileReplacementDataComparer Instance { get; } = new();
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private FileReplacementDataComparer() { }

    public bool Equals(FileReplacementData? x, FileReplacementData? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x == null || y == null || !PathComparer.Equals(x.Hash, y.Hash) || !PathComparer.Equals(x.FileSwapPath, y.FileSwapPath))
        {
            return false;
        }

        return x.GamePaths.SequenceEqual(y.GamePaths, PathComparer) || x.GamePaths.ToHashSet(PathComparer).SetEquals(y.GamePaths);
    }

    public int GetHashCode(FileReplacementData file)
    {
        var hash = new HashCode();
        hash.Add(file.Hash, PathComparer);
        hash.Add(file.FileSwapPath, PathComparer);

        return hash.ToHashCode();
    }

    public static bool SameFiles(IReadOnlyList<FileReplacementData> previous, IReadOnlyList<FileReplacementData> current)
    {
        return previous.SequenceEqual(current, Instance) || previous.ToHashSet(Instance).SetEquals(current);
    }
}