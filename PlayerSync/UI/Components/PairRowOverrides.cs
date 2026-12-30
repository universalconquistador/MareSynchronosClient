namespace MareSynchronos.UI.Components;

public sealed class PairRowOverrides
{
    private readonly Dictionary<string, (PairRowOverride Row, string[] Users)> _definitions = new(StringComparer.Ordinal);
    private volatile Dictionary<string, PairRowOverride> _rows = new(StringComparer.Ordinal);

    private int _version;
    public int Version => Volatile.Read(ref _version);
    public event Action? SortChanged;
    public IReadOnlyDictionary<string, PairRowOverride> ByUid => _rows;

    public bool Set(int version, string id, PairRowOverride? row = null, string[]? users = null)
    {
        lock (_definitions)
        {
            if (version != _version || !_definitions.TryGetValue(id, out var current) && row == null)
            {
                return false;
            }

            _definitions[id] = (row ?? current.Row, users ?? current.Users ?? []);
            Rebuild();

            return true;
        }
    }

    public void Clear(bool usersOnly = false)
    {
        lock (_definitions)
        {
            Interlocked.Increment(ref _version);
            if (usersOnly)
            {
                foreach (var (id, definition) in _definitions)
                {
                    _definitions[id] = (definition.Row, []);
                }
            }
            else
            {
                _definitions.Clear();
            }

            Rebuild();
        }
    }

    private void Rebuild()
    {
        var rows = new Dictionary<string, PairRowOverride>(StringComparer.Ordinal);
        foreach (var (row, users) in _definitions.Values)
        {
            foreach (var uid in users)
            {
                if (!rows.TryGetValue(uid, out var existing) || row.SortPriority > existing.SortPriority)
                {
                    rows[uid] = row;
                }
            }
        }

        // readers may still be drawing the previous version
        var previous = _rows;
        _rows = rows;
        if (rows.Any(entry => entry.Value.SortPriority != (previous.GetValueOrDefault(entry.Key)?.SortPriority ?? 0))
            || previous.Any(entry => entry.Value.SortPriority != 0 && !rows.ContainsKey(entry.Key)))
        {
            SortChanged?.Invoke();
        }
    }
}