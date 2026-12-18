using System.Buffers.Binary;
using System.IO.Compression;

namespace MareSynchronos.Interop;

public static class PenumbraMetadata
{
    private static ReadOnlySpan<byte> Header => "\u0001META0001"u8;
    private const int RequiredSections = 7;

    // Penumbra META0001: sizeof(identifier) + sizeof(entry), in export order
    private static readonly (string Name, int Width)[] WireSections = [
        ("IMC", 14), ("EQP", 12), ("EQDP", 8), ("EST", 8), ("RSP", 6),
        ("GMP", 7), ("GlobalEQP", 8), ("ATCH", 72), ("SHP", 45), ("ATR", 45)
    ];

    public readonly record struct Section(string Name, int Width, ReadOnlyMemory<byte> Before, ReadOnlyMemory<byte> After)
    {
        public HashSet<ReadOnlyMemory<byte>> Records(ReadOnlyMemory<byte> rows)
        {
            var records = new HashSet<ReadOnlyMemory<byte>>(rows.Length / Width, RecordComparer.Instance);
            for (int offset = 0; offset < rows.Length; offset += Width)
            {
                if (!records.Add(rows.Slice(offset, Width)))
                {
                    throw new InvalidDataException($"Duplicate {Name} record");
                }
            }

            return records;
        }

        public bool Equivalent => Before.Span.SequenceEqual(After.Span) || (Before.Length == After.Length && Records(Before).SetEquals(Records(After)));
    }

    private sealed class RecordComparer : IEqualityComparer<ReadOnlyMemory<byte>>
    {
        public static RecordComparer Instance { get; } = new();
        public bool Equals(ReadOnlyMemory<byte> left, ReadOnlyMemory<byte> right)
        {
            return left.Span.SequenceEqual(right.Span);
        }

        public int GetHashCode(ReadOnlyMemory<byte> value)
        {
            var hash = new HashCode();
            hash.AddBytes(value.Span);

            return hash.ToHashCode();
        }
    }

    public static bool AreEquivalent(string before, string after)
    {
        try
        {
            return ReadSections(Inflate(before), Inflate(after)).All(section => section.Equivalent);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
            return false;
        }
    }

    public static IEnumerable<Section> ReadSections(byte[] before, byte[] after)
    {
        if (!before.AsSpan().StartsWith(Header) || !after.AsSpan().StartsWith(Header))
        {
            throw new InvalidDataException("Unknown metadata header");
        }

        int previous = Header.Length, current = Header.Length;
        foreach (var (name, width) in WireSections)
        {
            bool optional = name is "ATCH" or "SHP" or "ATR";

            yield return new(name, width, ReadSection(before, ref previous, width, optional), ReadSection(after, ref current, width, optional));
        }

        if (previous != before.Length || current != after.Length)
        {
            throw new InvalidDataException("Unexpected trailing metadata");
        }
    }

    public static (byte? Variant, byte? Default) GetWeaponMaterials(string encoded, ushort set, ushort body, ushort variant)
    {
        const byte weapon = 13; // Penumbra.GameData.Enums.ObjectType.Weapon
        byte? fallback = null;
        try
        {
            // IMC is the first META0001 section. Read only its 8-byte identifiers and 6-byte entries.
            using var compressed = new MemoryStream(Convert.FromBase64String(encoded));
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            Span<byte> row = stackalloc byte[WireSections[0].Width];
            gzip.ReadExactly(row[..(Header.Length + sizeof(int))]);
            if (!row.StartsWith(Header))
            {
                return default;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(row[Header.Length..]);
            for (int i = 0; i < count; i++)
            {
                gzip.ReadExactly(row);
                if (row[3] != weapon || BinaryPrimitives.ReadUInt16LittleEndian(row) != set || BinaryPrimitives.ReadUInt16LittleEndian(row[4..]) != body)
                {
                    continue;
                }

                if (row[2] == variant)
                {
                    return (row[8], fallback);
                }

                if (row[2] == 0)
                {
                    fallback = row[8];
                }
            }

            return (null, fallback);
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException)
        {
            return default;
        }
    }

    public static string NormalizeEmpty(string encoded)
    {
        if (encoded.Length is 0 or > 128)
        {
            return encoded;
        }

        try
        {
            var data = Inflate(encoded);
            int length = data.Length - Header.Length;
            if (length >= RequiredSections * sizeof(int) && length <= WireSections.Length * sizeof(int) && length % sizeof(int) == 0
                && data.AsSpan().StartsWith(Header) && !data.AsSpan(Header.Length).ContainsAnyExcept((byte)0))
            {
                return string.Empty;
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException)
        {
            // Let Penumbra validate the original payload
        }

        return encoded;
    }

    public static byte[] Inflate(string encoded)
    {
        // Bound the optional comparison on incoming pair data. Larger exports follow normal application
        const int limit = 256 * 1024;
        if (encoded.Length == 0)
        {
            var empty = new byte[Header.Length + RequiredSections * sizeof(int)];
            Header.CopyTo(empty);

            return empty;
        }

        if (encoded.Length > limit)
        {
            throw new InvalidDataException("Outside the metadata comparison size limit");
        }

        using var compressed = new MemoryStream(Convert.FromBase64String(encoded));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var output = new MemoryStream();
        Span<byte> buffer = stackalloc byte[4096];
        int count;
        while ((count = gzip.Read(buffer)) > 0)
        {
            if (output.Length + count > limit)
            {
                throw new InvalidDataException("Outside the metadata comparison size limit");
            }

            output.Write(buffer[..count]);
        }

        return output.ToArray();
    }

    private static ReadOnlyMemory<byte> ReadSection(byte[] data, ref int offset, int width, bool optional)
    {
        if (optional && offset == data.Length)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        if (data.Length - offset < sizeof(int))
        {
            throw new InvalidDataException("Missing metadata section");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
        offset += sizeof(int);
        if (count < 0 || count > (data.Length - offset) / width)
        {
            throw new InvalidDataException("Invalid metadata section length");
        }

        var rows = data.AsMemory(offset, count * width);
        offset += rows.Length;

        return rows;
    }

}