using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.UI.ModernUi;
using System.Collections.Immutable;
using System.Numerics;
using TerritoryTools;

namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private (uint Id, string Name)[]? _zoneSyncTowns;
    private (uint Id, string Name)[]? _zoneSyncDistricts;
    private static readonly string[] ZoneSyncRegionOrder = ["North America", "Europe", "Japan", "Oceania", "China", "Korea"];
    private Dictionary<string, (uint DataCenterId, string DataCenter, (uint Id, string Name)[] Worlds)[]>? _zoneSyncWorlds;
    private string[]? _zoneSyncZones;
    private string[]? _filteredZones;
    private string[] _blockedZones = [];
    private ImmutableHashSet<uint>? _lastBlockedIds;
    private string _zoneSearch = string.Empty;
    private string? _selectedZone;

    private void SaveZoneSyncPreferences()
    {
        _zoneSyncConfigService.Save();
        _zoneSyncManager.ScheduleGroupZoneSync(preferencesChanged: true);
    }

    private void DrawZoneSyncAreas()
    {
        var config = _zoneSyncConfigService.Current;
        var style = ImGui.GetStyle();
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(style.IndentSpacing * 0.5f, 0f));
        using var table = ImRaii.Table("##zoneSyncAreas", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoSavedSettings);
        if (!table)
        {
            return;
        }

        _zoneSyncTowns ??= TerritoryStaticMap.TownTerritoryIds.Select(id => (id, _dalamudUtilService.GetZoneSyncName(id))).ToArray();
        _zoneSyncDistricts ??= TerritoryStaticMap.Map.Where(entry => !entry.Value)
            .Select(entry => _dalamudUtilService.GetTerritory(entry.Key))
            .OfType<Lumina.Excel.Sheets.TerritoryType>()
            .Where(t => t.TerritoryIntendedUse.RowId == 13)
            .Select(t => (t.PlaceNameRegion.RowId, t.PlaceName.Value.Name.ToString())).ToArray();

        bool changed = false;

        bool Option(string label, bool enabled, string? help = null, bool parent = false)
        {
            if (!ZoneSyncRowVisible())
            {
                return enabled;
            }

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.InfoForeground, condition: parent))
            {
                changed |= ImGui.Checkbox(label, ref enabled);
            }

            if (help != null)
            {
                _uiShared.DrawHelpText(help);
            }

            return enabled;
        }

        ImGui.TableNextColumn();
        config.EnableTownSync = Option("Towns", config.EnableTownSync, "All major towns in the game.", parent: true);
        using (ImRaii.Disabled(!config.EnableTownSync))
        {
            using (ImRaii.PushIndent())
            {
                changed |= DrawZoneSyncChoices(_zoneSyncTowns, config.DisabledTownIds, out var towns);
                config.DisabledTownIds = towns;
            }
        }

        ImGui.TableNextColumn();
        config.EnableFieldSync = Option("Open Fields", config.EnableFieldSync, "Outdoor zones in the game.", parent: true);
        config.EnableDungeonSync = Option("Dungeons", config.EnableDungeonSync, "Dungeons, Trials, Raids, etc...", parent: true);

        config.EnableResidentialSync = Option("Residential", config.EnableResidentialSync, "Applies to each district's wards and interiors.", parent: true);
        using (ImRaii.Disabled(!config.EnableResidentialSync))
        {
            using (ImRaii.PushIndent())
            {
                changed |= DrawZoneSyncChoices(_zoneSyncDistricts, config.DisabledResidentialRegionIds, out var districts);
                config.DisabledResidentialRegionIds = districts;
            }
        }

        config.EnablePvpSync = Option("PvP", config.EnablePvpSync, "Frontline, Rival Wings, and Crystalline Conflict.", parent: true);
        using (ImRaii.Disabled(!config.EnablePvpSync))
        {
            using (ImRaii.PushIndent())
            {
                config.EnableFrontlineSync = Option("Frontline", config.EnableFrontlineSync);
                config.EnableRivalWingsSync = Option("Rival Wings", config.EnableRivalWingsSync);
                config.EnableCrystallineConflictSync = Option("Crystalline Conflict", config.EnableCrystallineConflictSync);
            }
        }

        if (changed)
        {
            SaveZoneSyncPreferences();
        }
    }

    private static bool ZoneSyncRowVisible()
    {
        var size = new Vector2(ImGui.GetFrameHeight());
        if (ImGui.IsRectVisible(size))
        {
            return true;
        }

        ImGui.Dummy(size);

        return false;
    }

    private static bool DrawZoneSyncChoices((uint Id, string Name)[] choices, ImmutableHashSet<uint> disabled, out ImmutableHashSet<uint> result, bool inTable = false)
    {
        result = disabled;
        if (!inTable && choices.Length > 0)
        {
            var height = choices.Length * ImGui.GetFrameHeightWithSpacing() - ImGui.GetStyle().ItemSpacing.Y;
            var size = new Vector2(ImGui.GetFrameHeight(), height);
            if (!ImGui.IsRectVisible(size))
            {
                ImGui.Dummy(size);

                return false;
            }
        }

        foreach (var (id, name) in choices)
        {
            if (inTable)
            {
                ImGui.TableNextColumn();
            }

            if (!ZoneSyncRowVisible())
            {
                continue;
            }

            using var item = ImRaii.PushId((int)id);
            bool enabled = !disabled.Contains(id);
            if (ImGui.Checkbox(name, ref enabled))
            {
                result = enabled ? result.Remove(id) : result.Add(id);
            }
        }

        return result != disabled;
    }

    private void DrawZoneSyncWorlds()
    {
        _zoneSyncWorlds ??= _dalamudUtilService.GetZoneSyncWorlds()
            .GroupBy(w => w.Region, StringComparer.Ordinal)
            .ToDictionary(region => region.Key, region => region
            .GroupBy(w => (w.DataCenterId, w.DataCenter))
            .OrderBy(dc => dc.Key.DataCenter, StringComparer.Ordinal)
            .Select(dc => (dc.Key.DataCenterId, WorldLabel(dc.Key.DataCenter + " Data Center", $"Data Center {dc.Key.DataCenterId}"), dc.Select(w => (w.Id, Name: WorldLabel(w.Name, w.EnglishName)))
            .OrderBy(w => w.Name, StringComparer.Ordinal).ToArray()))
            .ToArray(), StringComparer.Ordinal);

        var config = _zoneSyncConfigService.Current;

        void DrawDataCenter(uint id, string name)
        {
            if (!ZoneSyncRowVisible())
            {
                return;
            }

            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.InfoForeground);
            bool enabled = !config.DisabledDataCenterIds.Contains(id);
            if (ImGui.Checkbox(name, ref enabled))
            {
                config.DisabledDataCenterIds = enabled ? config.DisabledDataCenterIds.Remove(id) : config.DisabledDataCenterIds.Add(id);
                SaveZoneSyncPreferences();
            }
        }

        foreach (var region in ZoneSyncRegionOrder)
        {
            if (!_zoneSyncWorlds.TryGetValue(region, out var dataCenters) || !ImGui.CollapsingHeader(region, ImGuiTreeNodeFlags.DefaultOpen))
            {
                continue;
            }

            bool splitWorlds = dataCenters.Length == 1;
            if (splitWorlds)
            {
                DrawDataCenter(dataCenters[0].DataCenterId, dataCenters[0].DataCenter);
            }

            using var id = ImRaii.PushId(region);
            using var tableIndent = ImRaii.PushIndent(condition: splitWorlds);
            using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, UiScale.ScaledVector(8f, 6f), condition: !splitWorlds);
            var flags = ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings;
            using var table = ImRaii.Table("##zoneSyncWorlds", 2, splitWorlds ? flags : flags | ImGuiTableFlags.BordersInnerH);
            if (!table)
            {
                continue;
            }

            foreach (var (dataCenterId, dataCenter, worlds) in dataCenters)
            {
                if (!splitWorlds)
                {
                    ImGui.TableNextColumn();
                    DrawDataCenter(dataCenterId, dataCenter);
                }

                using var worldIndent = ImRaii.PushIndent(condition: !splitWorlds);
                using var disabledDataCenter = ImRaii.Disabled(config.DisabledDataCenterIds.Contains(dataCenterId));
                if (DrawZoneSyncChoices(worlds, config.DisabledWorldIds, out var disabled, inTable: splitWorlds))
                {
                    config.DisabledWorldIds = disabled;
                    SaveZoneSyncPreferences();
                }
            }
        }

        static unsafe string WorldLabel(string name, string fallback)
        {
            var font = ImGui.GetFont();
            foreach (var c in name)
            {
                if (c > 127 && font.FindGlyphNoFallback(c) == null)
                {
                    return fallback;
                }
            }

            return name;
        }
    }

    private void DrawZoneSyncBlocklist()
    {
        var config = _zoneSyncConfigService.Current;
        var zones = _dalamudUtilService.ZoneSyncZones;
        _zoneSyncZones ??= zones.Select(group => group.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        bool blocklistChanged = _lastBlockedIds != config.BlockedTerritoryIds;
        if (blocklistChanged)
        {
            _lastBlockedIds = config.BlockedTerritoryIds;
            _blockedZones = _zoneSyncZones.Where(name => config.BlockedTerritoryIds.Overlaps(zones[name])).ToArray();
        }

        UiSharedService.TextWrapped("Blocking a zone applies to all territories with the same name.");
        var available = ImGui.GetContentRegionAvail();
        var tableWidth = MathF.Max(1f, available.X - UiScale.ScaledFloat(8f));
        var buttonSize = new Vector2(ImGui.GetFrameHeight());
        var cellPadding = UiScale.ScaledVector(8f, 2f);
        var listHeight = MathF.Max(4 * ImGui.GetFrameHeightWithSpacing(), available.Y - ImGui.GetFrameHeight() - 4 * cellPadding.Y - UiScale.ScaledFloat(8f));

        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, cellPadding);
        using var lists = ImRaii.Table("##zoneLists", 3, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoSavedSettings, new Vector2(tableWidth, 0));
        if (!lists)
        {
            return;
        }

        ImGui.TableSetupColumn("##all", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##arrows", ImGuiTableColumnFlags.WidthFixed, buttonSize.X);
        ImGui.TableSetupColumn("##blocked", ImGuiTableColumnFlags.WidthStretch);

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        bool searchChanged = ImGui.InputTextWithHint("##zoneSearch", "Search zones by name", ref _zoneSearch, 100);
        if (searchChanged || _filteredZones == null)
        {
            var search = _zoneSearch.Trim();
            _filteredZones = search.Length == 0 ? _zoneSyncZones : _zoneSyncZones.Where(name => name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        int blockedIndex = Array.BinarySearch(_blockedZones, _selectedZone, StringComparer.OrdinalIgnoreCase);
        if ((searchChanged || blocklistChanged) && blockedIndex < 0 && !_filteredZones.Contains(_selectedZone, StringComparer.OrdinalIgnoreCase))
        {
            _selectedZone = null;
        }

        ImGui.TableSetColumnIndex(2);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"Blocked Zones ({_blockedZones.Length})");

        ImGui.TableNextColumn();
        if (DrawZoneList("##allZones", _filteredZones, listHeight, _blockedZones, searchChanged ? 0 : -1) is string availableZone)
        {
            _selectedZone = availableZone;
            blockedIndex = -1;
        }

        ImGui.TableNextColumn();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (listHeight - 2 * buttonSize.Y - ImGui.GetStyle().ItemSpacing.Y) / 2);
        using (ImRaii.Disabled(_selectedZone == null || blockedIndex >= 0))
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero))
            {
                using (_uiShared.IconFont.Push())
                {
                    if (ImGui.Button(FontAwesomeIcon.ArrowRight.ToIconString(), buttonSize))
                    {
                        config.BlockedTerritoryIds = config.BlockedTerritoryIds.Union(zones[_selectedZone!]);
                        SaveZoneSyncPreferences();
                    }
                }
            }
        }
        UiSharedService.AttachToolTip("Block selected zone");

        using (ImRaii.Disabled(blockedIndex < 0))
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero))
            {
                using (_uiShared.IconFont.Push())
                {
                    if (ImGui.Button(FontAwesomeIcon.ArrowLeft.ToIconString(), buttonSize))
                    {
                        config.BlockedTerritoryIds = config.BlockedTerritoryIds.Except(zones[_selectedZone!]);
                        _selectedZone = null;
                        SaveZoneSyncPreferences();
                    }
                }
            }
        }
        UiSharedService.AttachToolTip("Unblock selected zone");

        ImGui.TableNextColumn();
        if (DrawZoneList("##blockedZones", _blockedZones, listHeight, scrollTo: blocklistChanged ? blockedIndex : -1) is string blocked)
        {
            _selectedZone = blocked;
        }
    }

    private string? DrawZoneList(string label, string[] entries, float height, string[]? disabled = null, int scrollTo = -1)
    {
        using var box = ImRaii.ListBox(label, new Vector2(ImGui.GetContentRegionAvail().X, height));
        if (!box)
        {
            return null;
        }

        if (scrollTo >= 0)
        {
            ImGui.SetScrollY(MathF.Max(0, scrollTo * ImGui.GetTextLineHeightWithSpacing() - height / 2));
        }

        if (entries.Length == 0)
        {
            ImGui.TextDisabled("No entries");

            return null;
        }

        string? clicked = null;
        float width = ImGui.GetContentRegionAvail().X;
        ImGuiListClipper clipper = new(); // prevent long lists from tanking FPS, this is important
        clipper.Begin(entries.Length);
        while (clipper.Step())
        {
            for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var name = entries[i];
                bool blocked = disabled != null && Array.BinarySearch(disabled, name, StringComparer.OrdinalIgnoreCase) >= 0;
                bool selected = !blocked && string.Equals(_selectedZone, name, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(name, selected, blocked ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
                {
                    clicked = name;
                }

                if (ImGui.IsItemHovered() && ImGui.CalcTextSize(name).X > width)
                {
                    UiSharedService.AttachToolTip(name);
                }
            }
        }

        clipper.End();

        return clicked;
    }
}