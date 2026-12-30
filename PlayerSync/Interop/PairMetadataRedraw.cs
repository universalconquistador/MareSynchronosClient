using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Lumina.Data;
using MareSynchronos.Interop.Ipc;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MareSynchronos.Interop;

public sealed class PairMetadataRedraw
{
    public enum EquipmentImpact { None, Refresh, Redraw }

    public bool IsEquivalent { get; private set; } = true;

    private readonly record struct VisibilityChange(int Bits, int Expected);
    private readonly Dictionary<(int Slot, ushort Set, byte Variant), VisibilityChange> _visibilityChanges = [];
    public bool CanVerifyVisibility => _visibilityChanges.Count > 0;
    public bool IsVisibilityOnly => CanVerifyVisibility && !_hasOtherChanges;
    private bool _hasOtherChanges;

    private readonly HashSet<ushort> _sets = [];
    private readonly HashSet<ushort> _fullRedrawSets = [];
    private readonly HashSet<(int Slot, ushort Set, byte Variant)> _changedImc = [];
    private readonly HashSet<(int Slot, ushort Set, byte Variant)> _fullRedrawImc = [];
    private Dictionary<(int Slot, ushort Set, byte Variant), int>? _expectedImcSounds;
    private readonly Dictionary<string, AttributeChange> _attributes = new(StringComparer.Ordinal);
    private int _attributeSlots;

    private sealed class AttributeChange
    {
        public int Slots;
        public readonly Dictionary<(int Slot, ushort? Set, ushort Race), (bool? Before, bool? After)> Rules = [];

        // Penumbra checks the specific set first, then race, then slot. Without a rule a custom attribute is enabled
        public bool? ExpectedIfChanged(int slot, ushort set, ushort race)
        {
            bool? before = null, after = null;
            Check(slot, set, race);
            Check(slot, set, 0);
            Check(slot, null, race);
            Check(-1, null, race);
            Check(slot, null, 0);
            Check(-1, null, 0);

            return (before ?? true) == (after ?? true) ? null : after ?? true;

            void Check(int ruleSlot, ushort? ruleSet, ushort ruleRace)
            {
                if ((before == null || after == null) && Rules.TryGetValue((ruleSlot, ruleSet, ruleRace), out var rule))
                {
                    before ??= rule.Before;
                    after ??= rule.After;
                }
            }
        }
    }

    // Unknown metadata keeps the ordinary redraw. Visibility can be checked against the drawn equipment
    public static PairMetadataRedraw? Compare(string before, string after, ILogger logger, Guid app, Func<string, FileResource?> getGameFile)
    {
        try
        {
            var result = new PairMetadataRedraw();
            int defaultEstRows = 0;
            foreach (var section in PenumbraMetadata.ReadSections(PenumbraMetadata.Inflate(before), PenumbraMetadata.Inflate(after)))
            {
                var (name, _, oldRows, newRows) = section;
                if (oldRows.Span.SequenceEqual(newRows.Span))
                {
                    continue;
                }

                var changed = section.Records(oldRows);
                var current = section.Records(newRows);
                changed.SymmetricExceptWith(current);
                if (changed.Count == 0)
                {
                    continue;
                }

                result.IsEquivalent = false;
                result._hasOtherChanges |= name is not "IMC";
                bool supported = name switch
                {
                    "IMC" => result.CompareImcEntries(changed, current, getGameFile),
                    "ATR" => result.CompareAttributes(changed, section),
                    "EQP" or "EQDP" or "GMP" or "EST" => result.CompareEquipmentSets(name, changed, getGameFile, ref defaultEstRows),
                    _ => false,
                };

                if (!supported)
                {
                    logger.LogTrace("[REDRAW] app: {app} changed {section} metadata requires ordinary redraw", app, name);

                    return null;
                }
            }

            if (logger.IsEnabled(LogLevel.Trace)) // Avoid joining the changed metadata sets, attributes and variants
            {
                logger.LogTrace("[REDRAW] app: {app} metadata changed equipment sets: [{sets}] IMC variants: {imcVariants} attributes: [{attributes}] equivalent: {equivalent}"
                    + " full redraw IMC (slot,set,variant) first 10: [{imc}] full redraw sets: [{fullSets}] EST rows matching game defaults: {defaultEstRows}",
                    app, string.Join(",", result._sets), result._changedImc.Count, string.Join(",", result._attributes.Keys), result.IsEquivalent,
                    string.Join(",", result._fullRedrawImc.Take(10)), string.Join(",", result._fullRedrawSets), defaultEstRows);
            }

            return result;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
            logger.LogTrace("[REDRAW] app: {app} metadata comparison unavailable: {reason}", app, ex.Message);

            return null;
        }
    }

    public unsafe bool HasStaleImcSoundOnFramework(nint address, ILogger logger, Guid app)
    {
        if (_expectedImcSounds == null)
        {
            return false;
        }

        var human = GetReadyHuman(address);
        if (human == null)
        {
            return true;
        }

        for (int slot = 0; slot < human->EquipmentModels.Length; ++slot)
        {
            var item = human->EquipmentModels[slot];
            if (!_expectedImcSounds.TryGetValue((slot, item.Id, item.Variant), out int expected))
            {
                continue;
            }

            var imc = human->IMCArray == null ? null : (ResourceHandle*)human->IMCArray[slot];
            // Load state 7 is success. Only inspect the handle attached to the drawn slot on the framework thread
            var entry = imc == null || imc->LoadState != 7 ? [] : GetImcEntry(imc->GetDataSpan(), slot % 5, item.Variant);
            int? actual = entry.IsEmpty ? null : BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]) >> 10;
            logger.LogTrace("[REDRAW] app: {app} drawn IMC sound slot: {slot} set: {set} variant: {variant} expected: {expected} actual: {actual}", app, slot, item.Id, item.Variant, expected, actual);
            if (actual != expected)
            {
                return true;
            }
        }

        return false;
    }

    public unsafe bool? IsVisibilityCurrentOnFramework(nint address, ILogger logger, Guid app)
    {
        var human = GetReadyHuman(address);
        if (!CanVerifyVisibility || human == null)
        {
            return null;
        }

        bool verified = false;
        bool incomplete = false;
        // Prefixes of the variant attributes in Human equipment slot order (atr_mv_a through atr_wv_j)
        ReadOnlySpan<byte> prefixes = "mtgdsenwrr"u8;
        for (int slot = 0; slot < prefixes.Length; ++slot)
        {
            var equipped = human->EquipmentModels[slot];
            if (!_visibilityChanges.TryGetValue((slot, equipped.Id, equipped.Variant), out var change))
            {
                continue;
            }

            var model = human->Models[slot];
            if (model == null || model->ModelResourceHandle == null)
            {
                incomplete = true;
                continue;
            }

            int found = 0, enabled = 0;
            foreach (var (attribute, index) in model->ModelResourceHandle->Attributes)
            {
                var name = attribute.AsSpan();
                if (name.Length != 8 || !name[..4].SequenceEqual("atr_"u8) || name[4] != prefixes[slot] || name[5] != 'v' || name[6] != '_' || name[7] < 'a' || name[7] > 'j')
                {
                    continue;
                }

                int bit = 1 << (name[7] - 'a');
                if ((change.Bits & bit) == 0)
                {
                    continue;
                }

                if ((uint)index >= 32 || (found & bit) != 0)
                {
                    incomplete = true;
                    continue;
                }

                found |= bit;
                if ((model->EnabledAttributeIndexMask & (1u << index)) != 0)
                {
                    enabled |= bit;
                }
            }

            logger.LogTrace("[REDRAW] app: {app} drawn IMC visibility slot: {slot} set: {set} variant: {variant} changed: {bits:X} found: {found:X} enabled: {enabled:X} expected: {expected:X}",
                app, slot, equipped.Id, equipped.Variant, change.Bits, found, enabled, change.Expected);
            if (enabled != (change.Expected & found))
            {
                return false;
            }

            incomplete |= found != change.Bits;
            verified |= found != 0;
        }

        return verified && !incomplete ? true : null;
    }

    public unsafe bool HasStaleAttributesOnFramework(nint address, ILogger logger, Guid app)
    {
        if (_attributeSlots == 0)
        {
            return false;
        }

        var human = GetReadyHuman(address);
        if (human == null)
        {
            return true;
        }

        // Penumbra's ATR rules cover playable race/sex codes (0101 through 1801) and the unspecified code
        ushort race = human->RaceSexId;
        if (race != 0 && (race is < 101 or > 1801 || race % 100 != 1))
        {
            return false;
        }

        for (int slot = 0; slot < 10; ++slot)
        {
            if ((_attributeSlots & (1 << slot)) == 0)
            {
                continue;
            }

            var model = human->Models[slot];
            if (model == null)
            {
                continue;
            }

            if (model->ModelResourceHandle == null)
            {
                return true;
            }

            EquipmentModelId equipment;
            human->GetEquipmentSlotModel(&equipment, (uint)slot);
            ushort set = equipment.Id;
            foreach (var (attribute, index) in model->ModelResourceHandle->Attributes)
            {
                if (!attribute.AsSpan().StartsWith("atrx_"u8))
                {
                    continue;
                }

                string name = attribute.ToString();
                if (!_attributes.TryGetValue(name, out var change) || (change.Slots & (1 << slot)) == 0 || change.ExpectedIfChanged(slot, set, race) is not { } expected)
                {
                    continue;
                }

                bool? actual = (uint)index < 32 ? (model->EnabledAttributeIndexMask & (1u << index)) != 0 : null;
                logger.LogTrace("[REDRAW] app: {app} drawn ATR slot: {slot} set: {set} attribute: {attribute} expected: {expected} actual: {actual}", app, slot, set, name, expected, actual);
                if (actual != expected)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public unsafe EquipmentImpact GetEquipmentImpactOnFramework(nint address)
    {
        if (_sets.Count == 0 && _changedImc.Count == 0 && _fullRedrawImc.Count == 0)
        {
            return EquipmentImpact.None;
        }

        var human = GetReadyHuman(address);
        bool requiresRedraw = _fullRedrawSets.Count != 0 || _fullRedrawImc.Count != 0;
        if (human == null)
        {
            return requiresRedraw ? EquipmentImpact.Redraw : EquipmentImpact.Refresh;
        }

        var character = (Character*)address;
        if (requiresRedraw && (Matches(_fullRedrawSets) || MatchesImc(_fullRedrawImc, human->EquipmentModels)))
        {
            return EquipmentImpact.Redraw;
        }

        return Matches(_sets) || MatchesImc(_changedImc, human->EquipmentModels) ? EquipmentImpact.Refresh : EquipmentImpact.None;

        // EQP on a body or leg can affect other slots. Look at both equipped and drawn sets
        bool Matches(HashSet<ushort> sets)
        {
            return sets.Count > 0 && (ContainsSet(character->DrawData.EquipmentModelIds, sets) || ContainsSet(human->EquipmentModels, sets) || ContainsSet(human->GlassesModels, sets));
        }

        static bool ContainsSet(ReadOnlySpan<EquipmentModelId> slots, HashSet<ushort> sets)
        {
            foreach (var item in slots)
            {
                if (sets.Contains(item.Id))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public static bool IsAppearanceResource(string path)
    {
        return path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);
    }

    public static void CaptureMissingEquipmentMaterials(IpcCallerPenumbra penumbra, ILogger logger, ushort index, nint address, Dictionary<string, HashSet<string>> bindings)
    {
        foreach (var path in GetMissingEquipmentMaterials(address))
        {
            var file = penumbra.ResolveGameObjectPath(path, index);
            if (string.IsNullOrEmpty(file) || string.Equals(path, file, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!bindings.TryGetValue(file, out var paths))
            {
                bindings.Add(file, paths = []);
            }

            paths.Add(path);
            logger.LogTrace("[REDRAW] sender retained unresolved equipment material index: {index} path: {path} resolved: {file}", index, path, file);
        }
    }

    private static ReadOnlySpan<byte> GetImcEntry(ReadOnlySpan<byte> file, int part, byte variant)
    {
        if (file.Length < 4 || variant > BinaryPrimitives.ReadUInt16LittleEndian(file))
        {
            return [];
        }

        ushort mask = BinaryPrimitives.ReadUInt16LittleEndian(file[2..]);
        int parts = BitOperations.PopCount(mask);
        int offset = 4 + 6 * (variant * parts + part);
        int flag = 1 << part;
        // The game lookup uses the slot index. A sparse layout with a gap before this slot is ambiguous
        if ((mask & flag) == 0 || BitOperations.PopCount((uint)(mask & (flag - 1))) != part || offset > file.Length - 6)
        {
            return [];
        }

        return file.Slice(offset, 6);
    }

    // Penumbra's resource tree omits null material slots, including valid modded materials whose textures failed to load
    // Use the drawn equipment model's own material names and the material variant from its active IMC
    // Basically this is used for syncing "broken state" for mods that might otherwise show differently from source to paired user
    private static unsafe List<string> GetMissingEquipmentMaterials(nint address)
    {
        List<string> missing = [];
        var draw = (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (draw == null || ((DrawObject*)draw)->Object.GetObjectType() != ObjectType.CharacterBase || draw->GetModelType() != CharacterBase.ModelType.Human
            || draw->Models == null || draw->IMCArray == null || draw->SlotCount < 10)
        {
            return missing;
        }

        var human = (Human*)draw;
        if (human->SlotNeedsUpdateBitfield != 0)
        {
            return missing;
        }

        for (int slot = 0; slot < 10; ++slot)
        {
            var model = draw->Models[slot];
            var imc = (ResourceHandle*)draw->IMCArray[slot];
            if (model == null || imc == null || model->Materials == null || model->MaterialCount is <= 0 or > 128
                || model->ModelResourceHandle == null || model->ModelResourceHandle->ModelData == null)
            {
                continue;
            }

            if (imc->LoadState != 7 || model->ModelResourceHandle->LoadState != 7)
            {
                continue;
            }

            var item = human->EquipmentModels[slot];
            var entry = GetImcEntry(imc->GetDataSpan(), slot % 5, item.Variant);
            if (entry.IsEmpty)
            {
                continue;
            }

            for (int i = 0; i < model->MaterialCount; ++i)
            {
                var material = model->Materials[i];
                if (material != null && material->MaterialResourceHandle != null)
                {
                    continue;
                }

                var name = model->ModelResourceHandle->GetMaterialFileNameBySlot((uint)i);
                if (name.Value == null)
                {
                    continue;
                }

                var fileName = name.ToString().TrimStart('/');
                if (fileName.Length < 14 || !fileName.StartsWith("mt_c", StringComparison.Ordinal) || fileName[8] is not ('e' or 'a')
                    || fileName.Contains('/') || fileName.Contains('\\') || !fileName.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                missing.Add($"chara/{(slot < 5 ? "equipment/e" : "accessory/a")}{item.Id:D4}/material/v{entry[0]:D4}/{fileName}");
            }
        }

        return missing;
    }

    private bool CompareEquipmentSets(string section, HashSet<ReadOnlyMemory<byte>> changed, Func<string, FileResource?> getGameFile, ref int defaultEstRows)
    {
        Dictionary<byte, byte[]?>? estFiles = null;
        foreach (var record in changed)
        {
            var row = record.Span;
            ushort set = BinaryPrimitives.ReadUInt16LittleEndian(row);
            if (set <= 1)
            {
                return false;
            }

            if (section is "EST")
            {
                // EST 74 and 75 belong to head and body equipment. Other ESTs govern hair and face
                byte slot = row[2];
                if (slot is not (74 or 75))
                {
                    return false;
                }

                estFiles ??= [];
                if (!estFiles.TryGetValue(slot, out var file))
                {
                    string path = slot == 74 ? "chara/xls/charadb/extra_met.est" : "chara/xls/charadb/extra_top.est";
                    estFiles[slot] = file = getGameFile(path)?.Data;
                }

                if (MatchesDefaultSkeleton(file, set, row))
                {
                    ++defaultEstRows;
                    continue;
                }
            }

            _sets.Add(set);
            if (section is "GMP" or "EST")
            {
                _fullRedrawSets.Add(set);
            }
        }

        return true;
    }

    private bool CompareAttributes(HashSet<ReadOnlyMemory<byte>> changed, PenumbraMetadata.Section section)
    {
        foreach (var record in changed)
        {
            var row = record.Span;
            int slot = BinaryPrimitives.ReadInt32LittleEndian(row);
            if ((uint)slot >= 10 || row[39] is <= 5 or > 30 || !row.Slice(8, 5).SequenceEqual("atrx_"u8))
            {
                return false;
            }

            string name = System.Text.Encoding.UTF8.GetString(row.Slice(8, row[39]));
            if (!_attributes.TryGetValue(name, out var change))
            {
                change = new();
                _attributes.Add(name, change);
            }

            change.Slots |= 1 << slot;
            _attributeSlots |= 1 << slot;
        }

        ReadAttributeRules(section.Before.Span, section.Width, current: false);
        ReadAttributeRules(section.After.Span, section.Width, current: true);

        return true;
    }

    private void ReadAttributeRules(ReadOnlySpan<byte> rows, int width, bool current)
    {
        for (int i = 0; i < rows.Length; i += width)
        {
            var row = rows.Slice(i, width);
            if (row[39] is 0 or > 30 || row[4] > 1 || row[44] > 1)
            {
                throw new InvalidDataException("Invalid ATR record");
            }

            string name = System.Text.Encoding.UTF8.GetString(row.Slice(8, row[39]));
            if (!_attributes.TryGetValue(name, out var change))
            {
                continue;
            }

            int slot = BinaryPrimitives.ReadInt32LittleEndian(row);
            ushort? set = row[4] == 0 ? null : BinaryPrimitives.ReadUInt16LittleEndian(row[6..]);
            ushort race = BinaryPrimitives.ReadUInt16LittleEndian(row[40..]);
            var key = (slot, set, race);
            change.Rules.TryGetValue(key, out var rule);
            if ((current ? rule.After : rule.Before) != null)
            {
                throw new InvalidDataException("Duplicate ATR identifier");
            }

            bool enabled = row[44] != 0;
            change.Rules[key] = current ? (rule.Before, enabled) : (enabled, rule.After);
        }
    }

    private static bool MatchesDefaultSkeleton(byte[]? file, ushort set, ReadOnlySpan<byte> row)
    {
        if (file == null || file.Length < sizeof(int))
        {
            return false;
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(file);
        if (count < 0 || count > (file.Length - sizeof(int)) / 6)
        {
            return false;
        }

        // EST stores sorted (set, gender/race) keys followed by skeleton IDs. A missing key means no extra skeleton
        uint key = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(row[4..]) << 16) | set;
        var keys = MemoryMarshal.Cast<byte, uint>(file.AsSpan(4, count * 4));
        int index = keys.BinarySearch(key);
        ushort skeleton = index < 0 ? (ushort)0 : BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(4 + count * 4 + index * 2));

        return skeleton == BinaryPrimitives.ReadUInt16LittleEndian(row[6..]);
    }

    private bool CompareImcEntries(HashSet<ReadOnlyMemory<byte>> changed, HashSet<ReadOnlyMemory<byte>> current, Func<string, FileResource?> getGameFile)
    {
        // The wire contains overrides only. An absent row restores the game's entry for that exact variant
        var entries = new Dictionary<ulong, (ReadOnlyMemory<byte> Before, ReadOnlyMemory<byte> After)>();
        foreach (var row in changed)
        {
            var bytes = row.Span;
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            entries.TryGetValue(id, out var pair);
            bool added = current.Contains(row);
            if (!(added ? pair.After : pair.Before).IsEmpty)
            {
                throw new InvalidDataException("Duplicate IMC identifier");
            }

            entries[id] = added ? (pair.Before, row) : (row, pair.After);
        }

        var files = new Dictionary<(byte Type, ushort Set), byte[]?>();
        bool visibilityOnly = true;
        foreach (var (before, after) in entries.Values)
        {
            var row = (after.IsEmpty ? before : after).Span;
            ushort set = BinaryPrimitives.ReadUInt16LittleEndian(row);
            byte variant = row[2], type = row[3];
            bool isSmallclothes = type == 11 && set == 0;
            if (type is not (3 or 11) || (set <= 1 && !isSmallclothes))
            {
                return false;
            }

            int slot = row[6] switch { 3 => 0, 4 => 1, 5 => 2, 7 => 3, 8 => 4, 9 => 5, 10 => 6, 11 => 7, 12 => 8, 14 => 9, _ => -1 };
            if (slot < 0 || type != (slot < 5 ? 11 : 3))
            {
                _sets.Add(set);
                _fullRedrawSets.Add(set);
                visibilityOnly = false;
                continue;
            }

            ReadOnlySpan<byte> previous = before.IsEmpty ? [] : before.Span[8..];
            ReadOnlySpan<byte> next = after.IsEmpty ? [] : after.Span[8..];
            if (before.IsEmpty || after.IsEmpty)
            {
                // Bound game-file reads for incoming data and reuse each file across its slots and variants
                if (!files.TryGetValue((type, set), out var file) && files.Count < 64)
                {
                    string path = slot < 5 ? $"chara/equipment/e{set:D4}/e{set:D4}.imc" : $"chara/accessory/a{set:D4}/a{set:D4}.imc";
                    files[(type, set)] = file = getGameFile(path)?.Data;
                }

                var original = GetImcEntry(file, slot % 5, variant);
                if (original.IsEmpty)
                {
                    _fullRedrawImc.Add((slot, set, variant));
                    visibilityOnly = false;
                    continue;
                }

                if (before.IsEmpty)
                {
                    previous = original;
                }
                else
                {
                    next = original;
                }
            }

            if (previous.SequenceEqual(next))
            {
                continue;
            }

            _changedImc.Add((slot, set, variant));
            int expected = BinaryPrimitives.ReadUInt16LittleEndian(next[2..]);
            int bits = expected ^ BinaryPrimitives.ReadUInt16LittleEndian(previous[2..]);
            bool effectsChanged = previous[1] != next[1] || !previous[4..].SequenceEqual(next[4..]);
            if ((bits & 0xFC00) != 0)
            {
                _expectedImcSounds ??= [];
                _expectedImcSounds[(slot, set, variant)] = expected >> 10;
                visibilityOnly = false;
            }

            if (effectsChanged)
            {
                _fullRedrawImc.Add((slot, set, variant));
            }

            if (effectsChanged || previous[0] != next[0])
            {
                visibilityOnly = false;
            }

            // The low ten bits are variant attributes a-j. The upper six select sounds
            bits &= 0x03FF;
            if (bits == 0)
            {
                continue;
            }

            if (!_visibilityChanges.TryAdd((slot, set, variant), new(bits, expected & bits)))
            {
                throw new InvalidDataException("Conflicting visibility rules for the same equipment variant");
            }
        }

        _hasOtherChanges |= !visibilityOnly;

        return true;
    }

    private static unsafe Human* GetReadyHuman(nint address)
    {
        if (address == 0)
        {
            return null;
        }

        var draw = (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (draw == null || ((DrawObject*)draw)->Object.GetObjectType() != ObjectType.CharacterBase || draw->GetModelType() != CharacterBase.ModelType.Human || draw->Models == null || draw->SlotCount < 10)
        {
            return null;
        }

        var human = (Human*)draw;

        return human->SlotNeedsUpdateBitfield == 0 ? human : null;
    }

    private static bool MatchesImc(HashSet<(int Slot, ushort Set, byte Variant)> entries, ReadOnlySpan<EquipmentModelId> equipment)
    {
        if (entries.Count > 0)
        {
            for (int slot = 0; slot < equipment.Length; ++slot)
            {
                if (entries.Contains((slot, equipment[slot].Id, equipment[slot].Variant)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}