using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PlayerSync.Services
{
    public class NamePlateManagerService : DisposableMediatorSubscriberBase, IHostedService
    {
        private readonly INamePlateGui _namePlateGui;
        private readonly PairManager _pairs;
        private readonly DalamudUtilService _dalamudUtilService;
        private readonly ILogger<NamePlateManagerService> _logger;
        private readonly MareConfigService _configService;
        private const ushort UiColorId = 41;
        private const int MaxNamePlateBytes = 511; // FFXIV formats the entire plate into 512 bytes including the terminator
        private const int UiColorWrapBytes = 12;
        private static readonly SeString PairedIndicator = new SeStringBuilder().AddUiForeground(UiColorId).Append(" ⇔").AddUiForegroundOff().Build();

        public NamePlateManagerService(ILogger<NamePlateManagerService> logger, MareMediator mediator, INamePlateGui namePlateGui,
            PairManager pairManager, DalamudUtilService dalamudUtilService, MareConfigService mareConfigService) : base(logger, mediator)
        {
            _namePlateGui = namePlateGui;
            _pairs = pairManager;
            _logger = logger;
            _dalamudUtilService = dalamudUtilService;
            _configService = mareConfigService;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogDebug("NamePlaterManager started.");
            _namePlateGui.OnNamePlateUpdate += UpdateNamePlate;
            Mediator.Subscribe<RedrawNameplateMessage>(this, (__) => _ = _dalamudUtilService.RunOnFrameworkThread(_namePlateGui.RequestRedraw));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _logger.LogTrace("Stopping NamePlateManager");
            _namePlateGui.OnNamePlateUpdate -= UpdateNamePlate;
            UnsubscribeAll();
            return Task.CompletedTask;
        }

        private void UpdateNamePlate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
        {
            var config = _configService.Current;
            var updateTag = config.ShowPairedIndicator || config.ShowPermsInsteadOfFCTags;
            if (!updateTag && !config.ShowNameHighlights) return;

            Dictionary<nint, Pair> visibleByAddress = new();
            foreach (var pair in _pairs.EnumerateVisiblePairs())
            {
                var address = pair.Address;
                if (address == nint.Zero)
                {
                    continue;
                }
                visibleByAddress.Add(address, pair);
            }

            foreach (var handle in handlers)
            {
                if (handle.NamePlateKind != NamePlateKind.PlayerCharacter) continue;
                var addr = handle.PlayerCharacter?.Address ?? nint.Zero;
                if (addr == nint.Zero) continue;
                if (!(handle.PlayerCharacter is IPlayerCharacter character && character.IsValid())) continue;
                if (handle.PlayerCharacter?.ObjectIndex is null or 0) continue;
                if (!visibleByAddress.TryGetValue(addr, out var pair)) continue;
                if (updateTag) UpdateFreeCompanyTag(handle, pair, config);

                bool highlightInDungeon = !_dalamudUtilService.IsBoundByDuty || config.HighlightNamesWhileInDungeons;
                bool highlightInPvp = !_dalamudUtilService.IsBoundByPvP || config.HighlightNamesWhileInPvP;

                if (config.ShowNameHighlights && (!IsFriend(handle) || config.IncludeFriendHighlights) && highlightInDungeon && highlightInPvp)
                {
                    var color = config.NameHighlightColor;
                    var textColor = MakeOpaque(color.Foreground);
                    var textGlow = MakeOpaque(color.Glow);

                    // workaround for now since 0 can mess with honorifics
                    if (textGlow == 0) textGlow = 4278255873;
                    handle.TextColor = textColor;
                    handle.EdgeColor = textGlow;
                }
            }
        }

        private static void UpdateFreeCompanyTag(INamePlateUpdateHandler handle, Pair pair, MareConfig config)
        {
            // Leave room for pending name and title colors without requesting their builders (which can rewrite the fields)
            var available = MaxNamePlateBytes - handle.GetFieldAsSpan(NamePlateStringField.StatusPrefix).Length - handle.GetFieldAsSpan(NamePlateStringField.Name).Length - UiColorWrapBytes;
            var title = handle.GetFieldAsSpan(NamePlateStringField.Title);
            if (handle.DisplayTitle && !title.IsEmpty) available -= title.Length + 1 + UiColorWrapBytes;

            var parts = handle.FreeCompanyTagParts;
            available -= Math.Max(UiColorWrapBytes, WrapSize(parts.OuterWrap)) + WrapSize(parts.TextWrap);
            var quoteSize = (parts.LeftQuote == null ? " «"u8.Length : Size(parts.LeftQuote)) + (parts.RightQuote == null ? "»"u8.Length : Size(parts.RightQuote));
            available -= quoteSize;
            var indicatorSize = config.ShowPairedIndicator ? Size(PairedIndicator) : 0;
            var enabled = config.PermsColorsEnabled;
            var disabled = config.PermsColorsDisabled;
            var text = config.ShowPermsInsteadOfFCTags ? BuildPermissions(pair, enabled, disabled) : parts.Text ?? GetUnquotedTag(handle);
            var textSize = Size(text);
            if (config.ShowPermsInsteadOfFCTags && textSize + indicatorSize > available)
            {
                text = BuildPermissions(pair, enabled with { Glow = 0 }, disabled with { Glow = 0 });
                textSize = Size(text);
                if (textSize > available)
                {
                    text = parts.Text ?? handle.InfoView.FreeCompanyTag;
                    textSize = Size(text);
                }
            }

            if (textSize == 0)
            {
                available += quoteSize;
                parts.LeftQuote = parts.RightQuote = SeString.Empty;
            }
            if (textSize > available)
            {
                handle.RemoveFreeCompanyTag();
                return;
            }

            // Dalamud quotes the text after all subscribers run, a suffix on the raw tag prevents it stripping the old quotes
            parts.Text = text;
            if (config.ShowPairedIndicator && textSize + indicatorSize <= available)
            {
                parts.RightQuote = new SeStringBuilder().Append(parts.RightQuote ?? "»").Append(PairedIndicator).Build();
            }

            static int Size(SeString? value) => value?.Payloads.Sum(p => p.Encode().Length) ?? 0;
            static int WrapSize((SeString, SeString)? wrap) => wrap is { } w ? Size(w.Item1) + Size(w.Item2) : 0;
        }

        private static SeString GetUnquotedTag(INamePlateUpdateHandler handle)
        {
            // keep a direct edit in the standard format as a decorated value can be left over from a prior redraw
            var tag = handle.GetFieldAsSpan(NamePlateStringField.FreeCompanyTag);

            return tag.StartsWith(" «"u8) && tag.EndsWith("»"u8) && !tag.StartsWith(" « «"u8) ? SeString.Parse(tag[3..^2]) : handle.InfoView.FreeCompanyTag;
        }

        private static SeString BuildPermissions(Pair pair, SeStringTextColors enabled, SeStringTextColors disabled)
        {
            var own = pair.UserPair.OwnPermissions;
            var other = pair.UserPair.OtherPermissions;
            var builder = new SeStringBuilder();
            builder.AddColoredText("", own.IsDisableSounds() || other.IsDisableSounds() ? disabled : enabled);
            builder.AddColoredText("", own.IsDisableAnimations() || other.IsDisableAnimations() ? disabled : enabled);
            builder.AddColoredText("", own.IsDisableVFX() || other.IsDisableVFX() ? disabled : enabled);

            return builder.Build();
        }

        private unsafe static bool IsFriend(INamePlateUpdateHandler handler) => ((Character*)handler.PlayerCharacter!.Address)->IsFriend;

        private static uint MakeOpaque(uint rgb)
        {
            if (rgb == 0) return 0;
            return (rgb & 0x00FFFFFF) | 0xFF000000; // ensure AA = 0xFF
        }
    }
}
