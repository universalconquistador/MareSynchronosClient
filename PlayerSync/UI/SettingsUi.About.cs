using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using MareSynchronos.Services.Models;
using MareSynchronos.UI.ModernUi;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text.Json;


namespace MareSynchronos.UI;

public partial class SettingsUi
{
    private UiNav.Tab<AboutTabs>? _selectedTabAbout;
    private ChangelogEntry[]? _changelog;

    private IReadOnlyList<UiNav.Tab<AboutTabs>>? _aboutTabs;
    private IReadOnlyList<UiNav.Tab<AboutTabs>> AboutTabsList => _aboutTabs ??=
    [
        new(AboutTabs.About, "About", DrawServiceAbout),
        new(AboutTabs.TermsOfService, "Terms of Service", DrawTermsOfService),
        new(AboutTabs.Changelog, "Changelog", DrawChangelog),
    ];

    private enum AboutTabs
    {
        About,
        TermsOfService,
        Changelog
    }

    private void DrawAboutSettings()
    {
        _lastTab = "Service";

        _selectedTabAbout = UiNav.DrawTabsUnderline(_theme, AboutTabsList, _selectedTabAbout, _uiShared.IconFont);

        var panelWidth = _selectedTabAbout.Id is AboutTabs.TermsOfService or AboutTabs.Changelog ? MathF.Max(1f, ImGui.GetContentRegionAvail().X - UiScale.ScaledFloat(8f)) : 0f;
        using var child = ImRaii.Child("##panel", new Vector2(panelWidth, 0f), false);

        _selectedTabAbout.TabAction.Invoke();
    }

    private void DrawServiceAbout()
    {
        _lastTab = "About";

        _uiShared.BigText("About");
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.TextWrapped("PlayerSync is developed, supported, and funded by the community. We make no money from this, it actually costs us money to run. " +
            "If you have found this service useful, please consider helping to ensure it can survive.");

        ImGuiHelpers.ScaledDummy(4);

        if (ImGui.Button("Ko-Fi"))
        {
            Util.OpenLink("https://ko-fi.com/playersync");
        }

        ImGui.SameLine();

        if (ImGui.Button("Patreon"))
        {
            Util.OpenLink("https://www.patreon.com/PlayerSync");
        }

        ImGuiHelpers.ScaledDummy(2);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(2);

        using (_uiShared.HeaderFont.Push())
        {
            ImGui.TextUnformatted($"PlayerSync version: {_uiShared.Version}");
            ImGui.TextUnformatted($"Max joinable Syncshells: {_uiShared.ApiController.ServerInfo.MaxGroupsJoinedByUser.ToString()}");
            ImGui.TextUnformatted($"Max users per Syncshell: {_uiShared.ApiController.ServerInfo.MaxGroupUserCount.ToString()}");
            ImGui.TextUnformatted($"Max MCDO slots available: {_uiShared.ApiController.ServerInfo.MaxCharaDataVanity.ToString()}");
        }
    }

    private void DrawTermsOfService()
    {
        _lastTab = "Terms of Service";

        var (terms, isLoading) = _apiController.TermsOfService;
        if (terms == null)
        {
            ImGui.TextUnformatted(isLoading ? "Loading Terms of Service..." : "Terms of Service are unavailable.");

            return;
        }

        if (!string.IsNullOrWhiteSpace(terms.Revision))
        {
            ImGui.TextUnformatted($"Revision {terms.Revision}");
        }

        if (!string.IsNullOrWhiteSpace(terms.EffectiveDate))
        {
            ImGui.TextUnformatted($"Effective {terms.EffectiveDate}");
        }

        foreach (var section in terms.Sections ?? [])
        {
            if (section == null)
            {
                continue;
            }

            ImGuiHelpers.ScaledDummy(5f);
            if (!string.IsNullOrWhiteSpace(section.Heading))
            {
                _uiShared.HeaderText(section.Heading);
            }

            bool paragraphSpacing = false;
            foreach (var paragraph in section.Paragraphs ?? [])
            {
                if (paragraph == null || (string.IsNullOrWhiteSpace(paragraph.Text) && paragraph.Bullets?.Any(bullet => !string.IsNullOrWhiteSpace(bullet?.Text)) != true))
                {
                    continue;
                }

                if (paragraphSpacing)
                {
                    ImGuiHelpers.ScaledDummy(5f);
                }
                paragraphSpacing = true;

                if (!string.IsNullOrWhiteSpace(paragraph.Text))
                {
                    UiSharedService.TextWrapped(paragraph.Text);
                }

                foreach (var bullet in paragraph.Bullets ?? [])
                {
                    if (bullet == null || string.IsNullOrWhiteSpace(bullet.Text))
                    {
                        continue;
                    }

                    ImGui.Bullet();
                    UiSharedService.TextWrapped(bullet.Text);

                    if (bullet.SubBullets?.Length > 0)
                    {
                        using var indent = ImRaii.PushIndent(ImGui.GetStyle().IndentSpacing);
                        foreach (var subBullet in bullet.SubBullets)
                        {
                            if (!string.IsNullOrWhiteSpace(subBullet))
                            {
                                ImGui.Bullet();
                                UiSharedService.TextWrapped(subBullet);
                            }
                        }
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(10f);
    }

    private void DrawChangelog()
    {
        _lastTab = "Changelog";

        var releases = _changelog ??= LoadChangelog();
        if (releases.Length == 0)
        {
            ImGui.TextUnformatted("No changelog entries available.");

            return;
        }

        for (int index = 0; index < releases.Length; index++)
        {
            var release = releases[index];
            var flags = index == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;

            if (ImGui.CollapsingHeader($"PlayerSync {release.Version}", flags))
            {
                foreach (var entry in release.Entries)
                {
                    ImGui.Bullet();
                    UiSharedService.TextWrapped(entry);
                }
            }
        }
    }

    private ChangelogEntry[] LoadChangelog()
    {
        var assembly = typeof(SettingsUi).Assembly; // get the MareSempiterne.dll
        var releases = new SortedDictionary<Version, ChangelogEntry>();
        foreach (var resourceName in assembly.GetManifestResourceNames()) // this will grab the jsons from the resource folder
        {
            if (!resourceName.StartsWith("Changelogs.v", StringComparison.Ordinal)) // Changelogs folder, v.VERSION(type) = Changelogs.v for unique name key
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                continue;
            }

            try
            {
                var changelog = JsonSerializer.Deserialize<ChangelogEntry>(stream, JsonSerializerOptions.Web);
                if (changelog?.Entries is not { Length: > 0 } || !Version.TryParse(changelog.Version, out var version)) // we must name the files correctly for the Version parsing
                {
                    continue;
                }

                changelog.Entries = [.. changelog.Entries.Where(entry => !string.IsNullOrWhiteSpace(entry))];
                if (changelog.Entries.Length > 0)
                {
                    releases.TryAdd(version, changelog);
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Could not load changelog {resource}", resourceName);
            }
        }

        return [.. releases.Values.Reverse()]; // latest = newest first
    }
}
