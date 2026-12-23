using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.FileCache;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.Localization;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;

using Microsoft.Extensions.Logging;
using System.IdentityModel.Tokens.Jwt;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MareSynchronos.UI;

public partial class UiSharedService : DisposableMediatorSubscriberBase
{
    public const string TooltipSeparator = "--SEP--";
    public static readonly ImGuiWindowFlags PopupWindowFlags = ImGuiWindowFlags.NoResize |
                                               ImGuiWindowFlags.NoScrollbar |
                                           ImGuiWindowFlags.NoScrollWithMouse;

    public readonly FileDialogManager FileDialogManager;
    private const string _notesEnd = "##MARE_SYNCHRONOS_USER_NOTES_END##";
    private const string _notesStart = "##MARE_SYNCHRONOS_USER_NOTES_START##";
    private readonly ApiController _apiController;
    private readonly CacheMonitor _cacheMonitor;
    private readonly MareConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcManager _ipcManager;
    private readonly Dalamud.Localization _localization;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Dictionary<string, object?> _selectedComboItems = new(StringComparer.Ordinal);
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ITextureProvider _textureProvider;
    private readonly IDataManager _dataManager;
    private bool _brioExists = false;
    private bool _cacheDirectoryHasOtherFilesThanCache = false;
    private bool _cacheDirectoryIsValidPath = true;
    private bool _customizePlusExists = false;
    private string _customServerName = "";
    private string _customServerUri = "";
    private string _customServerAuth = "";
    private Task<Uri?>? _discordOAuthCheck;
    private Task<string?>? _discordOAuthGetCode;
    private CancellationTokenSource _discordOAuthGetCts = new();
    private Task<Dictionary<string, string>>? _discordOAuthUIDs;
    private bool _glamourerExists = false;
    private bool _heelsExists = false;
    private bool _honorificExists = false;
    private bool _isDirectoryWritable = false;
    private bool _isOneDrive = false;
    private bool _isPenumbraDirectory = false;
    private bool _moodlesExists = false;
    private bool _lociExists = false;
    private bool _stagehandExists = false;
    private Dictionary<string, DateTime> _oauthTokenExpiry = new();
    private bool _penumbraExists = false;
    private bool _petNamesExists = false;
    private int _serverSelectionIndex = -1;
    private string? _version = null;

    public UiSharedService(ILogger<UiSharedService> logger, IpcManager ipcManager, ApiController apiController,
        CacheMonitor cacheMonitor, FileDialogManager fileDialogManager,
        MareConfigService configService, DalamudUtilService dalamudUtil, IDalamudPluginInterface pluginInterface,
        ITextureProvider textureProvider,
        Dalamud.Localization localization,
        ServerConfigurationManager serverManager, MareMediator mediator, IDataManager dataManager) : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _apiController = apiController;
        _cacheMonitor = cacheMonitor;
        FileDialogManager = fileDialogManager;
        _configService = configService;
        _dalamudUtil = dalamudUtil;
        _pluginInterface = pluginInterface;
        _textureProvider = textureProvider;
        _localization = localization;
        _serverConfigurationManager = serverManager;
        _dataManager = dataManager;
        _localization.SetupWithLangCode("en");

        _isDirectoryWritable = IsDirectoryWritable(_configService.Current.CacheFolder);

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
        {
            _penumbraExists = _ipcManager.Penumbra.APIAvailable;
            _glamourerExists = _ipcManager.Glamourer.APIAvailable;
            _customizePlusExists = _ipcManager.CustomizePlus.APIAvailable;
            _heelsExists = _ipcManager.Heels.APIAvailable;
            _honorificExists = _ipcManager.Honorific.APIAvailable;
            _moodlesExists = _ipcManager.Moodles.APIAvailable;
            _lociExists = _ipcManager.Loci.APIAvailable;
            _petNamesExists = _ipcManager.PetNames.APIAvailable;
            _brioExists = _ipcManager.Brio.APIAvailable;
            _stagehandExists = _ipcManager.Stagehand.APIAvailable;
        });

        UidFont = _pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkMedium, new()
            {
                SizePx = 35
            }));
        });
        HeaderFont = _pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkMedium, new()
            {
                SizePx = 23
            }));
        });
        GameFont = _pluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new(GameFontFamilyAndSize.Axis12));
        IconFont = _pluginInterface.UiBuilder.IconFontFixedWidthHandle;
    }

    public string Version => _version ??= Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty;

    public static string DoubleNewLine => Environment.NewLine + Environment.NewLine;
    public ApiController ApiController => _apiController;

    public bool EditTrackerPosition { get; set; }

    public IFontHandle GameFont { get; init; }
    public bool HasValidPenumbraModPath => !(_ipcManager.Penumbra.ModDirectory ?? string.Empty).IsNullOrEmpty() && Directory.Exists(_ipcManager.Penumbra.ModDirectory);

    public IFontHandle IconFont { get; init; }
    public bool IsInGpose => _dalamudUtil.IsInGpose;

    public Dictionary<uint, string> JobData => _dalamudUtil.JobData.Value;
    public string PlayerName => _dalamudUtil.PlayerName;
    public string PlayerTargetName => _dalamudUtil.TargetName;
    public string PlayerSoftTargetname => _dalamudUtil.SoftTargetName;
    public string PlayerFocusTargetname => _dalamudUtil.FocusTargetName;
    public IFontHandle UidFont { get; init; }
    public IFontHandle HeaderFont { get; init; }
    public Dictionary<ushort, string> WorldData => _dalamudUtil.WorldData.Value;
    public uint WorldId => _dalamudUtil.GetHomeWorldId();

    public static void CenterOnOpen(bool firstTimeOnly = false)
    {
        var viewport = ImGui.GetMainViewport();
        var center = viewport.WorkPos + (viewport.WorkSize * 0.5f);

        ImGui.SetNextWindowPos(center, firstTimeOnly ? ImGuiCond.FirstUseEver : ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
    }

    public static void CopyUidOnClick(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return;

        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (ImGui.IsItemClicked())
        {
            ImGui.SetClipboardText(uid);
        }
    }

    public static void AttachToolTip(string text, string? unwrappedFooter = null)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(UiScale.ScaledFloat(5f), UiScale.ScaledFloat(5f))))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, UiScale.ScaledFloat(6f)))
        {
            ImGui.BeginTooltip();

            float wrapWidth = ImGui.GetFontSize() * 35f;
            if (unwrappedFooter != null)
            {
                wrapWidth = MathF.Max(wrapWidth, ImGui.CalcTextSize(unwrappedFooter).X);
            }

            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);

            if (text.Contains(TooltipSeparator, StringComparison.Ordinal))
            {
                var splitText = text.Split(TooltipSeparator, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < splitText.Length; i++)
                {
                    ImGui.TextUnformatted(splitText[i]);
                    if (i != splitText.Length - 1) ImGui.Separator();
                }
            }
            else
            {
                ImGui.TextUnformatted(text);
            }

            ImGui.PopTextWrapPos();
            if (unwrappedFooter != null)
            {
                ImGui.Separator();
                ImGui.TextUnformatted(unwrappedFooter);
            }

            ImGui.EndTooltip();
        }
    }

    public static string ByteToString(long bytes, bool addSuffix = true)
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

    public static string ApproxElapsedTimeToString(TimeSpan elapsedTime)
    {
        if (elapsedTime.TotalSeconds < 1.0f)
        {
            return "just now";
        }
        else if (elapsedTime.TotalMinutes < 1.0f)
        {
            return "recently";
        }
        else if (elapsedTime.TotalHours < 1.0f)
        {
            int minutes = (int)Math.Floor(elapsedTime.TotalMinutes);
            return minutes != 1 ? $"{minutes} minutes ago" : $"{minutes} minute ago";
        }
        else
        {
            int hours = (int)Math.Floor(elapsedTime.TotalHours);
            return hours != 1 ? $"{hours} hours ago" : $"{hours} hour ago";
        }
    }

    public static void CenterNextWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    public static uint Color(byte r, byte g, byte b, byte a)
    { uint ret = a; ret <<= 8; ret += b; ret <<= 8; ret += g; ret <<= 8; ret += r; return ret; }

    public static uint Color(Vector4 color)
    {
        uint ret = (byte)(color.W * 255);
        ret <<= 8;
        ret += (byte)(color.Z * 255);
        ret <<= 8;
        ret += (byte)(color.Y * 255);
        ret <<= 8;
        ret += (byte)(color.X * 255);
        return ret;
    }

    public static void ColorText(string text, Vector4 color)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    public static void ColorTextWrapped(string text, Vector4 color, float wrapPos = 0)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        TextWrapped(text, wrapPos);
    }

    public (bool, Vector4) ShouldHighlightOnHover(Pair pair)
    {
        bool shouldHighlightTarget = !string.IsNullOrWhiteSpace(_dalamudUtil.TargetName)
                        && !string.IsNullOrWhiteSpace(pair.PlayerName)
                        && _dalamudUtil.TargetName == pair.PlayerName;

        bool shouldHighlightSoftTarget = !string.IsNullOrWhiteSpace(_dalamudUtil.SoftTargetName)
            && !string.IsNullOrWhiteSpace(pair.PlayerName)
            && _dalamudUtil.SoftTargetName == pair.PlayerName;


        bool shouldHighlightMouseOverTarget = !string.IsNullOrWhiteSpace(_dalamudUtil.MouseOverTargetName)
            && !string.IsNullOrWhiteSpace(pair.PlayerName)
            && _dalamudUtil.MouseOverTargetName == pair.PlayerName;

        bool shouldHighlight = shouldHighlightTarget || shouldHighlightSoftTarget || shouldHighlightMouseOverTarget;
        var highlightColor = shouldHighlightTarget ? ImGuiColors.ParsedGreen : shouldHighlightSoftTarget ? ImGuiColors.TankBlue : ImGuiColors.DalamudYellow;

        return (shouldHighlight, highlightColor);
    }

    internal static readonly (CharacterDataFilterReason Reason, string Name)[] FilteringFeatures =
    [
        (CharacterDataFilterReason.None, "All features"),
        (CharacterDataFilterReason.Ipc, "IPC filter"),
        (CharacterDataFilterReason.Manual, "Manual filter"),
        (CharacterDataFilterReason.Temporary, "Temporary filter"),
        (CharacterDataFilterReason.Threshold, "Auto Threshold Pausing"),
        (CharacterDataFilterReason.ModFiltering, "Mod Filtering")
    ];

    internal static string GetAppearanceFilterText(CharacterDataFilterReason filterReasons, string? temporaryReason)
    {
        var text = string.Empty;
        foreach (var (reason, name) in FilteringFeatures)
        {
            if ((filterReasons & reason) == CharacterDataFilterReason.None)
            {
                continue;
            }

            var label = reason == CharacterDataFilterReason.Temporary && !string.IsNullOrEmpty(temporaryReason) ? temporaryReason : name;
            text = text.Length == 0 ? label : $"{text}, {label}";
        }

        return text;
    }

    public static void AttachPairNameToolTip(Pair pair, CharacterDataFilterReason filterReasons, string? actions = null)
    {
        if ((filterReasons != CharacterDataFilterReason.None || pair.HasFilteredFiles) && ImGui.IsItemHovered())
        {
            var message = filterReasons == CharacterDataFilterReason.None ? "Some mod files are filtered."
                : $"Appearance is being filtered ({GetAppearanceFilterText(filterReasons, pair.TemporaryAppearanceFilterReason)})";
            if (actions == null)
            {
                ImGui.SetTooltip(message);

                return;
            }

            actions = message + TooltipSeparator + actions;
        }

        if (actions != null)
        {
            AttachToolTip(actions);
        }
    }

    public (bool Enabled, uint Color) GetPairNameColorForUiList(Pair pair, CharacterDataFilterReason filterReasons = CharacterDataFilterReason.None)
    {
        if (filterReasons != CharacterDataFilterReason.None)
        {
            return (true, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        }

        var (shouldHighlight, highlightColor) = ShouldHighlightOnHover(pair);
        if (shouldHighlight)
        {
            return (true, Color(highlightColor));
        }

        var usePairColor = pair.IsDirectlyPaired && _configService.Current.ColorCodeDirectPairNames;
        var pairColor = _configService.Current.DirectPairNameColor.Foreground | 0xFF000000u;
        return (usePairColor, pairColor);
    }

    public static bool CtrlPressed() => (GetKeyState(0xA2) & 0x8000) != 0 || (GetKeyState(0xA3) & 0x8000) != 0;

    public static void DrawGrouped(Action imguiDrawAction, float rounding = 5f, float? expectedWidth = null)
    {
        var cursorPos = ImGui.GetCursorPos();
        using (ImRaii.Group())
        {
            if (expectedWidth != null)
            {
                ImGui.Dummy(new(expectedWidth.Value, 0));
                ImGui.SetCursorPos(cursorPos);
            }

            imguiDrawAction.Invoke();
        }

        ImGui.GetWindowDrawList().AddRect(
            ImGui.GetItemRectMin() - ImGui.GetStyle().ItemInnerSpacing,
            ImGui.GetItemRectMax() + ImGui.GetStyle().ItemInnerSpacing,
            Color(ImGuiColors.DalamudGrey2), rounding);
    }

    public static void DrawGroupedCenteredColorText(string text, Vector4 color, float? maxWidth = null)
    {
        var availWidth = ImGui.GetContentRegionAvail().X;
        var textWidth = ImGui.CalcTextSize(text, wrapWidth: availWidth).X;
        if (maxWidth != null && textWidth > maxWidth * ImGuiHelpers.GlobalScale) textWidth = maxWidth.Value * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth / 2f) - (textWidth / 2f));
        DrawGrouped(() =>
        {
            ColorTextWrapped(text, color, ImGui.GetCursorPosX() + textWidth);
        }, expectedWidth: maxWidth == null ? null : maxWidth * ImGuiHelpers.GlobalScale);
    }

    public static void DrawOutlinedFont(string text, Vector4 fontColor, Vector4 outlineColor, int thickness)
    {
        var original = ImGui.GetCursorPos();

        using (ImRaii.PushColor(ImGuiCol.Text, outlineColor))
        {
            ImGui.SetCursorPos(original with { Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
        }

        using (ImRaii.PushColor(ImGuiCol.Text, fontColor))
        {
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
        }
    }

    public static void DrawOutlinedFont(ImDrawListPtr drawList, string text, Vector2 textPos, uint fontColor, uint outlineColor, int thickness)
    {
        drawList.AddText(textPos with { Y = textPos.Y - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { Y = textPos.Y + thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X + thickness },
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y - thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y - thickness),
            outlineColor, text);

        drawList.AddText(textPos, fontColor, text);
        drawList.AddText(textPos, fontColor, text);
    }

    public static void DrawTree(string leafName, Action drawOnOpened, ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None, string? uid = null)
    {
        using var tree = ImRaii.TreeNode(leafName, flags);
        CopyUidOnClick(uid);
        if (tree)
        {
            drawOnOpened();
        }
    }

    public static Vector4 GetBoolColor(bool input) => input ? ImGuiColors.ParsedGreen : ImGuiColors.DalamudRed;

    public static string GetNotes(IEnumerable<Pair> pairs)
    {
        StringBuilder sb = new();
        sb.AppendLine(_notesStart);
        foreach (var entry in pairs)
        {
            var note = entry.GetNote();
            if (note.IsNullOrEmpty()) continue;

            sb.Append(entry.UserData.UID).Append(":\"").Append(note).AppendLine("\"");
        }
        sb.AppendLine(_notesEnd);

        return sb.ToString();
    }

    public static float GetWindowContentRegionWidth()
    {
        return ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
    }

    public static bool IsDirectoryWritable(string dirPath, bool throwIfFails = false)
    {
        try
        {
            using FileStream fs = File.Create(
                       Path.Combine(
                           dirPath,
                           Path.GetRandomFileName()
                       ),
                       1,
                       FileOptions.DeleteOnClose);
            return true;
        }
        catch
        {
            if (throwIfFails)
                throw;

            return false;
        }
    }

    public static void ScaledNextItemWidth(float width)
    {
        ImGui.SetNextItemWidth(width * ImGuiHelpers.GlobalScale);
    }

    public static void ScaledSameLine(float offset)
    {
        ImGui.SameLine(offset * ImGuiHelpers.GlobalScale);
    }

    public static void SetScaledWindowSize(float width, bool centerWindow = true)
    {
        var newLineHeight = ImGui.GetCursorPosY();
        ImGui.NewLine();
        newLineHeight = ImGui.GetCursorPosY() - newLineHeight;
        var y = ImGui.GetCursorPos().Y + ImGui.GetWindowContentRegionMin().Y - newLineHeight * 2 - ImGui.GetStyle().ItemSpacing.Y;

        SetScaledWindowSize(width, y, centerWindow, scaledHeight: true);
    }

    public static void SetScaledWindowSize(float width, float height, bool centerWindow = true, bool scaledHeight = false)
    {
        ImGui.SameLine();
        var x = width * ImGuiHelpers.GlobalScale;
        var y = scaledHeight ? height : height * ImGuiHelpers.GlobalScale;

        if (centerWindow)
        {
            CenterWindow(x, y);
        }

        ImGui.SetWindowSize(new Vector2(x, y));
    }

    public static bool ShiftPressed() => (GetKeyState(0xA1) & 0x8000) != 0 || (GetKeyState(0xA0) & 0x8000) != 0;

    public static void TextWrapped(string text, float wrapPos = 0)
    {
        ImGui.PushTextWrapPos(wrapPos);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    public static Vector4 UploadColor((long, long) data) => data.Item1 == 0 ? ImGuiColors.DalamudGrey :
        data.Item1 == data.Item2 ? ImGuiColors.ParsedGreen : ImGuiColors.DalamudYellow;

    public bool ApplyNotesFromClipboard(string notes, bool overwrite)
    {
        var splitNotes = notes.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();
        var splitNotesStart = splitNotes.FirstOrDefault();
        var splitNotesEnd = splitNotes.LastOrDefault();
        if (!string.Equals(splitNotesStart, _notesStart, StringComparison.Ordinal) || !string.Equals(splitNotesEnd, _notesEnd, StringComparison.Ordinal))
        {
            return false;
        }

        splitNotes.RemoveAll(n => string.Equals(n, _notesStart, StringComparison.Ordinal) || string.Equals(n, _notesEnd, StringComparison.Ordinal));

        foreach (var note in splitNotes)
        {
            try
            {
                var splittedEntry = note.Split(":", 2, StringSplitOptions.RemoveEmptyEntries);
                var uid = splittedEntry[0];
                var comment = splittedEntry[1].Trim('"');
                if (_serverConfigurationManager.GetNoteForUid(uid) != null && !overwrite) continue;
                _serverConfigurationManager.SetNoteForUid(uid, comment);
            }
            catch
            {
                Logger.LogWarning("Could not parse {note}", note);
            }
        }

        _serverConfigurationManager.SaveNotes();

        return true;
    }

    public void BigText(string text, Vector4? color = null)
    {
        FontText(text, UidFont, color);
    }

    public void HeaderText(string text, Vector4? color = null)
    {
        FontText(text, HeaderFont, color);
    }

    public void BooleanToColoredIcon(bool value, bool inline = true)
    {
        using var colorgreen = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen, value);
        using var colorred = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed, !value);

        if (inline) ImGui.SameLine();

        if (value)
        {
            IconText(FontAwesomeIcon.Check);
        }
        else
        {
            IconText(FontAwesomeIcon.Times);
        }
    }

    public void DrawCacheDirectorySetting()
    {
        ImGuiHelpers.ScaledDummy(5);
        ColorTextWrapped("Note: The storage folder should be somewhere close to root (i.e. C:\\SyncStorage) in a new empty folder. DO NOT point this to your game folder. DO NOT point this to your Penumbra folder.", ImGuiColors.DalamudYellow);
        ColorTextWrapped("Do NOT share this folder with other syncs, it will conflict and cause issues.", ImGuiColors.DalamudRed);
        var cacheDirectory = _configService.Current.CacheFolder;
        ImGui.InputText("Storage Folder##cache", ref cacheDirectory, 255, ImGuiInputTextFlags.ReadOnly);

        ImGui.SameLine();
        using (ImRaii.Disabled(_configService.Current.FirstTimeSetupComplete ? _cacheMonitor.PlayerSyncWatcher != null : _cacheMonitor.IsScanRunning))
        {
            if (IconButton(FontAwesomeIcon.Folder))
            {
                FileDialogManager.OpenFolderDialog("Pick PlayerSync Storage Folder", (success, path) =>
                {
                    if (!success) return;

                    _isOneDrive = path.Contains("onedrive", StringComparison.OrdinalIgnoreCase);
                    _isPenumbraDirectory = string.Equals(path.ToLowerInvariant(), _ipcManager.Penumbra.ModDirectory?.ToLowerInvariant(), StringComparison.Ordinal);
                    var files = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
                    _cacheDirectoryHasOtherFilesThanCache = false;
                    foreach (var file in files)
                    {
                        var fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.Length != 40 && !string.Equals(fileName, "desktop", StringComparison.OrdinalIgnoreCase))
                        {
                            _cacheDirectoryHasOtherFilesThanCache = true;
                            Logger.LogWarning("Found illegal file in {path}: {file}", path, file);
                            break;
                        }
                    }
                    var dirs = Directory.GetDirectories(path);
                    if (dirs.Any())
                    {
                        _cacheDirectoryHasOtherFilesThanCache = true;
                        Logger.LogWarning("Found folders in {path} not belonging to PlayerSync: {dirs}", path, string.Join(", ", dirs));
                    }

                    _isDirectoryWritable = IsDirectoryWritable(path);
                    _cacheDirectoryIsValidPath = PathRegex().IsMatch(path);

                    if (!string.IsNullOrEmpty(path)
                        && Directory.Exists(path)
                        && _isDirectoryWritable
                        && !_isPenumbraDirectory
                        && !_isOneDrive
                        && !_cacheDirectoryHasOtherFilesThanCache
                        && _cacheDirectoryIsValidPath
                        && (_configService.Current.FirstTimeSetupComplete || !_cacheMonitor.IsScanRunning))
                    {
                        var defaultCompactorOn = !_configService.Current.FirstTimeSetupComplete && (string.IsNullOrWhiteSpace(_configService.Current.CacheFolder) 
                            || (_cacheMonitor.PlayerSyncWatcher != null && !_cacheMonitor.StorageisNTFS));
                        if (!_configService.Current.FirstTimeSetupComplete && !string.Equals(_configService.Current.CacheFolder, path, StringComparison.OrdinalIgnoreCase))
                        {
                            _configService.Current.InitialScanComplete = false;
                        }

                        _configService.Current.CacheFolder = path;
                        _cacheMonitor.StartPlayerSyncWatcher(path);

                        if (!OperatingSystem.IsWindows() || _dalamudUtil.IsWine)
                        {
                            _configService.Current.UseCompactor = false;
                        }
                        else if (_cacheMonitor.PlayerSyncWatcher != null)
                        {
                            _configService.Current.UseCompactor = _cacheMonitor.StorageisNTFS && (defaultCompactorOn || _configService.Current.UseCompactor);
                        }

                        _configService.Save();
                        _cacheMonitor.InvokeScan();
                    }
                }, _dalamudUtil.IsWine ? @"Z:\" : @"C:\");
            }
        }
        if (_configService.Current.FirstTimeSetupComplete && _cacheMonitor.PlayerSyncWatcher != null)
        {
            AttachToolTip("Stop the Monitoring before changing the Storage folder. As long as monitoring is active, you cannot change the Storage folder location.");
        }

        if (_isPenumbraDirectory)
        {
            ColorTextWrapped("Do not point the storage path directly to the Penumbra directory. If necessary, make a subfolder in it.", ImGuiColors.DalamudRed);
        }
        else if (_isOneDrive)
        {
            ColorTextWrapped("Do not point the storage path to a folder in OneDrive. Do not use OneDrive folders for any Mod related functionality.", ImGuiColors.DalamudRed);
        }
        else if (!_isDirectoryWritable)
        {
            ColorTextWrapped("The folder you selected does not exist or cannot be written to. Please provide a valid path.", ImGuiColors.DalamudRed);
        }
        else if (_cacheDirectoryHasOtherFilesThanCache)
        {
            ColorTextWrapped("Your selected directory has files or directories inside that are not PlayerSync related. Use an empty directory or a previous PlayerSync storage directory only.", ImGuiColors.DalamudRed);
        }
        else if (!_cacheDirectoryIsValidPath)
        {
            ColorTextWrapped("Your selected directory contains characters unreadable by FFXIV. " +
                             "Restrict yourself to latin letters (A-Z), and avoid illegal characters (< > : \" | ? *).", ImGuiColors.DalamudRed);
        }

        float maxCacheSize = (float)_configService.Current.MaxLocalCacheInGiB;
        if (ImGui.SliderFloat("Maximum Storage Size in GiB", ref maxCacheSize, 1f, 200f, "%.2f GiB"))
        {
            _configService.Current.MaxLocalCacheInGiB = maxCacheSize;
            _configService.Save();
        }
        DrawHelpText("The storage is automatically governed by PlayerSync. It will clear itself automatically once it reaches the set capacity by removing the oldest unused files. You typically do not need to clear it yourself.");
    }

    private static float ListEditorWidth => ImGui.GetContentRegionAvail().X * 0.5f;

    public (string? Value, bool Add) DrawListEditorControls(string title, string description, string hint, int maxLength,
        ref string input, ref string? selection, Func<string, bool>? canAdd = null)
    {
        Ui.AddVerticalSpace(5);
        BigText(title);
        Ui.AddVerticalSpace(2);
        TextWrapped(description);
        Ui.AddVerticalSpace(5);

        const string add = "Add";
        const string remove = "Remove";
        var style = ImGui.GetStyle();
        float width = ListEditorWidth;
        float actionsWidth = GetIconTextButtonSize(FontAwesomeIcon.Plus, add) + style.ItemSpacing.X + GetIconTextButtonSize(FontAwesomeIcon.Trash, remove);
        float inputWidth = width - actionsWidth - style.ItemSpacing.X;
        bool inline = inputWidth >= ImGui.CalcTextSize(hint).X + 2 * style.FramePadding.X;

        ImGui.SetNextItemWidth(inline ? inputWidth : width);
        ImGui.InputTextWithHint("##listInput", hint, ref input, maxLength);
        if (inline)
        {
            ImGui.SameLine();
        }

        (string? Value, bool Add) change = default;
        var value = input.Trim();
        using (ImRaii.Disabled(value.Length == 0 || canAdd?.Invoke(value) == false))
        {
            if (IconTextButton(FontAwesomeIcon.Plus, add))
            {
                change = (value, true);
                input = string.Empty;
            }
        }

        if (actionsWidth <= width)
        {
            ImGui.SameLine();
        }

        using (ImRaii.Disabled(selection == null))
        {
            if (IconTextButton(FontAwesomeIcon.Trash, remove))
            {
                change = (selection, false);
                selection = null;
            }
        }

        return change;
    }

    public static void DrawListEntries(IEnumerable<(string Value, string? Name)> entries, ref string? selection,
        StringComparison comparison = StringComparison.Ordinal, bool copyOnClick = false)
    {
        var style = ImGui.GetStyle();
        float height = 5 * ImGui.GetTextLineHeightWithSpacing() - style.ItemSpacing.Y + 2 * style.FramePadding.Y;
        using (var box = ImRaii.ListBox("##listEntries", new Vector2(ListEditorWidth, height)))
        {
            if (box)
            {
                bool hasSelection = false;
                int i = 0;
                float rowWidth = ImGui.GetContentRegionAvail().X;
                foreach (var (value, name) in entries)
                {
                    bool selected = string.Equals(selection, value, comparison);
                    var display = string.IsNullOrWhiteSpace(value) ? "(blank entry)" : string.IsNullOrWhiteSpace(name) ? value : $"{value} ({name})";

                    if (ImGui.Selectable($"{display}##{i++}", selected))
                    {
                        selection = value;
                        selected = true;
                    }

                    if (copyOnClick)
                    {
                        CopyUidOnClick(value);
                    }

                    if (ImGui.IsItemHovered() && ImGui.CalcTextSize(display).X > rowWidth)
                    {
                        AttachToolTip(display);
                    }

                    hasSelection |= selected;
                }

                if (i == 0)
                {
                    ImGui.TextDisabled("No entries yet");
                }

                if (!hasSelection)
                {
                    selection = null;
                }
            }
        }

        Ui.AddVerticalSpace(5);
    }

    public string? DrawPausedPairFilters(string id, ref string filter)
    {
        var reason = DrawPairFilters(id, ref filter, PauseReasonText.FilterOptions, static reason => reason ?? PauseReasonText.AllPauseReasons);

        return string.Equals(reason, PauseReasonText.AllPauseReasons, StringComparison.Ordinal) ? null : reason;
    }

    public T? DrawPairFilters<T>(string id, ref string filter, IReadOnlyList<T> options, Func<T?, string> toName)
    {
        const string filterLabel = "Filter";
        var style = ImGui.GetStyle();
        var labelAndSpacingWidth = ImGui.CalcTextSize(filterLabel).X + style.ItemInnerSpacing.X + style.ItemSpacing.X;
        var width = MathF.Max(1f, MathF.Min(260f * ImGuiHelpers.GlobalScale, (ImGui.GetContentRegionAvail().X - labelAndSpacingWidth) / 2f));
        ImGui.SetNextItemWidth(width);
        var selected = DrawCombo($"###{id}", options, toName, initialSelectedItem: options[0]);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        ImGui.InputText($"{filterLabel}##{id}", ref filter, 128);

        return selected;
    }

    public T? DrawCombo<T>(string comboName, IEnumerable<T> comboItems, Func<T?, string> toName,
        Action<T?>? onSelected = null, T? initialSelectedItem = default)
    {
        if (!comboItems.Any()) return default;

        if (!_selectedComboItems.TryGetValue(comboName, out var selectedItem) && selectedItem == null)
        {
            selectedItem = initialSelectedItem;
            _selectedComboItems[comboName] = selectedItem;
        }

        if (ImGui.BeginCombo(comboName, selectedItem == null ? "Unset Value" : toName((T?)selectedItem)))
        {
            foreach (var item in comboItems)
            {
                bool isSelected = EqualityComparer<T>.Default.Equals(item, (T?)selectedItem);
                if (ImGui.Selectable(toName(item), isSelected))
                {
                    _selectedComboItems[comboName] = item!;
                    onSelected?.Invoke(item!);
                }
            }

            ImGui.EndCombo();
        }

        return (T?)_selectedComboItems[comboName];
    }

    public void DrawFileScanState()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("File Scanner Status:");
        ImGui.SameLine();
        if (_cacheMonitor.IsScanRunning)
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted("Scan is running");
            ImGui.TextUnformatted("Current Progress:");
            ImGui.SameLine();
            ImGui.TextUnformatted(_cacheMonitor.TotalFiles == 1
                ? "Collecting files"
                : $"Processing {_cacheMonitor.CurrentFileProgress}/{_cacheMonitor.TotalFilesStorage} from storage ({_cacheMonitor.TotalFiles} scanned in)");
            AttachToolTip("Note: it is possible to have more files in storage than scanned in, " +
                "this is due to the scanner normally ignoring those files but the game loading them in and using them on your character, so they get " +
                "added to the local storage.");
        }
        else if (_cacheMonitor.HaltScanLocks.Any(f => f.Value > 0))
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted("Halted (" + string.Join(", ", _cacheMonitor.HaltScanLocks.Where(f => f.Value > 0).Select(locker => locker.Key + ": " + locker.Value + " halt requests")) + ")");
            ImGui.SameLine();
            if (ImGui.Button("Reset halt requests##clearlocks"))
            {
                _cacheMonitor.ResetLocks();
            }
        }
        else
        {
            ImGui.TextUnformatted("Idle");
            if (_configService.Current.InitialScanComplete)
            {
                ImGui.SameLine();
                if (IconTextButton(FontAwesomeIcon.Play, "Force rescan"))
                {
                    _cacheMonitor.InvokeScan();
                }
            }
        }
    }

    public void DrawHelpText(string helpText)
    {
        ImGui.SameLine();
        IconText(FontAwesomeIcon.QuestionCircle, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        AttachToolTip(helpText);
    }

    public void DrawOAuth(ServerStorage selectedServer)
    {
        var oauthToken = selectedServer.OAuthToken;
        _ = ImRaii.PushIndent(10f);
        if (oauthToken == null)
        {
            if (_discordOAuthCheck == null)
            {
                if (IconTextButton(FontAwesomeIcon.QuestionCircle, "Check if Server supports Discord OAuth2"))
                {
                    _discordOAuthCheck = _serverConfigurationManager.CheckDiscordOAuth(_serverConfigurationManager.CurrentAuthServiceUri);
                }
            }
            else
            {
                if (!_discordOAuthCheck.IsCompleted)
                {
                    ColorTextWrapped($"Checking OAuth2 compatibility with {selectedServer.ServerUri}", ImGuiColors.DalamudYellow);
                }
                else
                {
                    if (_discordOAuthCheck.Result != null)
                    {
                        ColorTextWrapped("Server is compatible with Discord OAuth2", ImGuiColors.HealerGreen);
                    }
                    else
                    {
                        ColorTextWrapped("Server is not compatible with Discord OAuth2", ImGuiColors.DalamudRed);
                    }
                }
            }

            if (_discordOAuthCheck != null && _discordOAuthCheck.IsCompleted)
            {
                if (IconTextButton(FontAwesomeIcon.ArrowRight, "Authenticate with Server"))
                {
                    _discordOAuthGetCode = _serverConfigurationManager.GetDiscordOAuthToken(_discordOAuthCheck.Result!, _serverConfigurationManager.CurrentAuthServiceUri, _discordOAuthGetCts.Token);
                }
                else if (_discordOAuthGetCode != null && !_discordOAuthGetCode.IsCompleted)
                {
                    TextWrapped("A browser window has been opened, follow it to authenticate. Click the button below if you accidentally closed the window and need to restart the authentication.");
                    if (IconTextButton(FontAwesomeIcon.Ban, "Cancel Authentication"))
                    {
                        _discordOAuthGetCts = _discordOAuthGetCts.CancelRecreate();
                        _discordOAuthGetCode = null;
                    }
                }
                else if (_discordOAuthGetCode != null && _discordOAuthGetCode.IsCompleted)
                {
                    TextWrapped("Discord OAuth is completed, status: ");
                    ImGui.SameLine();
                    if (_discordOAuthGetCode.Result != null)
                    {
                        selectedServer.OAuthToken = _discordOAuthGetCode.Result;
                        _discordOAuthGetCode = null;
                        _serverConfigurationManager.Save();
                        ColorTextWrapped("Success", ImGuiColors.HealerGreen);
                    }
                    else
                    {
                        ColorTextWrapped("Failed, please check /xllog for more information", ImGuiColors.DalamudRed);
                    }
                }
            }
        }

        if (oauthToken != null)
        {
            if (!_oauthTokenExpiry.TryGetValue(oauthToken, out DateTime tokenExpiry))
            {
                try
                {
                    var handler = new JwtSecurityTokenHandler();
                    var jwt = handler.ReadJwtToken(oauthToken);
                    tokenExpiry = _oauthTokenExpiry[oauthToken] = jwt.ValidTo;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Could not parse OAuth token, deleting");
                    selectedServer.OAuthToken = null;
                    _serverConfigurationManager.Save();
                }
            }

            if (tokenExpiry > DateTime.UtcNow)
            {
                ColorTextWrapped($"OAuth2 is enabled, linked to: Discord User {_serverConfigurationManager.GetDiscordUserFromToken(selectedServer)}", ImGuiColors.HealerGreen);
                TextWrapped($"The OAuth2 token will expire on {tokenExpiry:yyyy-MM-dd} and automatically renew itself during login on or after {(tokenExpiry - TimeSpan.FromDays(7)):yyyy-MM-dd}.");
                using (ImRaii.Disabled(!CtrlPressed()))
                {
                    if (IconTextButton(FontAwesomeIcon.Exclamation, "Renew OAuth2 token manually") && CtrlPressed())
                    {
                        _ = _apiController.RenewOAuthAsync(selectedServer);
                    }
                }
                DrawHelpText("Hold CTRL to manually refresh your OAuth2 token. Normally you do not need to do this.");
                ImGuiHelpers.ScaledDummy(10f);

                if ((_discordOAuthUIDs == null || _discordOAuthUIDs.IsCompleted)
                    && IconTextButton(FontAwesomeIcon.Question, "Check Discord Connection"))
                {
                    _discordOAuthUIDs = _serverConfigurationManager.GetUIDsWithDiscordToken(_serverConfigurationManager.CurrentAuthServiceUri, oauthToken);
                }
                else if (_discordOAuthUIDs != null)
                {
                    if (!_discordOAuthUIDs.IsCompleted)
                    {
                        ColorTextWrapped("Checking UIDs on Server", ImGuiColors.DalamudYellow);
                    }
                    else
                    {
                        var foundUids = _discordOAuthUIDs.Result?.Count ?? 0;
                        var primaryUid = _discordOAuthUIDs.Result?.FirstOrDefault() ?? new KeyValuePair<string, string>(string.Empty, string.Empty);
                        var vanity = string.IsNullOrEmpty(primaryUid.Value) ? "-" : primaryUid.Value;
                        if (foundUids > 0)
                        {
                            ColorTextWrapped($"Found {foundUids} associated UIDs on the server, Primary UID: {primaryUid.Key} (Vanity UID: {vanity})",
                                ImGuiColors.HealerGreen);
                        }
                        else
                        {
                            ColorTextWrapped($"Found no UIDs associated to this linked OAuth2 account", ImGuiColors.DalamudRed);
                        }
                    }
                }
            }
            else
            {
                ColorTextWrapped("The OAuth2 token is stale and expired. Please renew the OAuth2 connection.", ImGuiColors.DalamudRed);
                if (IconTextButton(FontAwesomeIcon.Exclamation, "Renew OAuth2 connection"))
                {
                    selectedServer.OAuthToken = null;
                    _serverConfigurationManager.Save();
                    var urlToCheck = _serverConfigurationManager.CurrentAuthServiceUri;
                    _ = _serverConfigurationManager.CheckDiscordOAuth(urlToCheck)
                        .ContinueWith(async (urlTask) =>
                        {
                            var url = await urlTask.ConfigureAwait(false);
                            var token = await _serverConfigurationManager.GetDiscordOAuthToken(url!, urlToCheck, CancellationToken.None).ConfigureAwait(false);
                            selectedServer.OAuthToken = token;
                            _serverConfigurationManager.Save();
                            await _apiController.CreateConnectionsAsync().ConfigureAwait(false);
                        });
                }
            }

            DrawUnlinkOAuthButton(selectedServer);
        }
    }

    public bool DrawOtherPluginState()
    {
        ImFontPtr axisFont = default;
        ImGui.PushFont(axisFont);

        const string mandatoryLabel = "Mandatory Plugins:";
        float spacing = ImGui.GetStyle().ItemSpacing.X * 1.25f * ImGui.GetIO().FontGlobalScale;
        float firstPluginX = ImGui.GetCursorPosX() + ImGui.CalcTextSize(mandatoryLabel).X + spacing;

        ImGui.TextUnformatted(mandatoryLabel);
        DrawPluginState("Penumbra", _penumbraExists, _ipcManager.Penumbra.Description, _ipcManager.Penumbra.RepoUrl, firstPluginX, spacing);
        DrawPluginState("Glamourer", _glamourerExists, _ipcManager.Glamourer.Description, _ipcManager.Glamourer.RepoUrl, firstPluginX, spacing);

        ImGui.TextUnformatted("Optional Plugins:");
        DrawPluginState("SimpleHeels", _heelsExists, _ipcManager.Heels.Description, _ipcManager.Heels.RepoUrl, firstPluginX, spacing);
        DrawPluginState("Customize+", _customizePlusExists, _ipcManager.CustomizePlus.Description, _ipcManager.CustomizePlus.RepoUrl, firstPluginX, spacing);
        DrawPluginState("Honorific", _honorificExists, _ipcManager.Honorific.Description, _ipcManager.Honorific.RepoUrl, firstPluginX, spacing);

        string? moodlesLociStatus = _moodlesExists == _lociExists
            ? (_moodlesExists ? "Moodles and Loci are both installed and enabled. This is not supported - only one or the other should be enabled at a time." : "Neither Moodles nor Loci are enabled.")
            : null;
        if (_moodlesExists || !_lociExists)
        {
            DrawPluginState("Moodles", _moodlesExists && !_lociExists, _ipcManager.Moodles.Description, _ipcManager.Moodles.RepoUrl, firstPluginX, spacing, moodlesLociStatus);
        }
        if (_lociExists || !_moodlesExists)
        {
            DrawPluginState("Loci", _lociExists && !_moodlesExists, _ipcManager.Loci.Description, _ipcManager.Loci.RepoUrl, firstPluginX, spacing, moodlesLociStatus);
        }

        DrawPluginState("PetNicknames", _petNamesExists, _ipcManager.PetNames.Description, _ipcManager.PetNames.RepoUrl, firstPluginX, spacing);
        DrawPluginState("Brio", _brioExists, _ipcManager.Brio.Description, _ipcManager.Brio.RepoUrl, firstPluginX, spacing);
        DrawPluginState("Stagehand", _stagehandExists, _ipcManager.Stagehand.Description, _ipcManager.Stagehand.RepoUrl, firstPluginX, spacing);

        ImGui.PopFont();

        if (!_penumbraExists || !_glamourerExists)
        {
            ImGui.TextColored(ImGuiColors.DalamudRed, "You need to install both Penumbra and Glamourer and keep them up to date to use PlayerSync.");
            return false;
        }

        return true;
    }

    private void DrawPluginState(string name, bool available, string description, string repoUrl, float firstPluginX, float spacing, string? status = null)
    {
        const FontAwesomeIcon infoIcon = FontAwesomeIcon.InfoCircle;
        float iconSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        float entryWidth = ImGui.CalcTextSize(name).X + iconSpacing + GetIconSize(infoIcon).X;
        ImGui.SameLine(0, spacing);
        ImGui.SetCursorPosX(MathF.Max(firstPluginX, ImGui.GetCursorPosX()));
        if (entryWidth > ImGui.GetContentRegionAvail().X)
        {
            ImGui.NewLine();
            ImGui.SetCursorPosX(firstPluginX);
        }

        ColorText(name, GetBoolColor(available));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            AttachToolTip(status ?? (name + (available ? " is available and up to date." : " is unavailable or not up to date.")));
        }

        ImGui.SameLine(0, iconSpacing);
        IconText(infoIcon, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        DrawPluginInfoTooltip(description, repoUrl);
    }

    public static void DrawPluginInfoTooltip(string description, string repoUrl)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            return;
        }

        bool isDalamudRepo = string.Equals(repoUrl, "Dalamud", StringComparison.Ordinal);
        if (!isDalamudRepo)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                ImGui.SetClipboardText(repoUrl);
            }
        }

        string repoInfo = isDalamudRepo ? "From the official (Dalamud) plugin repository" : $"Click to copy: {repoUrl}";
        AttachToolTip(description, unwrappedFooter: repoInfo);
    }

    public int DrawServiceSelection(bool selectOnChange = false, bool showConnect = true)
    {
        string[] comboEntries = _serverConfigurationManager.GetServerNames();

        if (_serverSelectionIndex == -1)
        {
            _serverSelectionIndex = Array.IndexOf(_serverConfigurationManager.GetServerApiUrls(), _serverConfigurationManager.CurrentApiUrl);
        }
        if (_serverSelectionIndex == -1 || _serverSelectionIndex >= comboEntries.Length)
        {
            _serverSelectionIndex = 0;
        }
        for (int i = 0; i < comboEntries.Length; i++)
        {
            if (string.Equals(_serverConfigurationManager.CurrentServer?.ServerName, comboEntries[i], StringComparison.OrdinalIgnoreCase))
                comboEntries[i] += " [Current]";
        }
        if (ImGui.BeginCombo("Select Service", comboEntries[_serverSelectionIndex]))
        {
            for (int i = 0; i < comboEntries.Length; i++)
            {
                bool isSelected = _serverSelectionIndex == i;
                if (ImGui.Selectable(comboEntries[i], isSelected))
                {
                    _serverSelectionIndex = i;
                    if (selectOnChange)
                    {
                        _serverConfigurationManager.SelectServer(i);
                    }
                }

                if (isSelected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }

            ImGui.EndCombo();
        }

        if (showConnect)
        {
            ImGui.SameLine();
            var text = "Connect";
            if (_serverSelectionIndex == _serverConfigurationManager.CurrentServerIndex) text = "Reconnect";
            if (IconTextButton(FontAwesomeIcon.Link, text))
            {
                _serverConfigurationManager.SelectServer(_serverSelectionIndex);
                _ = _apiController.CreateConnectionsAsync();
            }
        }

        if (ImGui.TreeNode("Add Custom Service"))
        {
            ImGui.SetNextItemWidth(250);
            ImGui.InputText("Custom Service URI", ref _customServerUri, 255);
            ImGui.SetNextItemWidth(250);
            ImGui.InputText("Custom Service Auth", ref _customServerAuth, 255);
            ImGui.SetNextItemWidth(250);
            ImGui.InputText("Custom Service Name", ref _customServerName, 255);
            if (IconTextButton(FontAwesomeIcon.Plus, "Add Custom Service")
                && !string.IsNullOrEmpty(_customServerUri)
                && !string.IsNullOrEmpty(_customServerName))
            {
                _serverConfigurationManager.AddServer(new ServerStorage()
                {
                    ServerName = _customServerName,
                    ServerUri = _customServerUri,
                    ServerAuth = _customServerAuth,
                    UseOAuth2 = true
                });
                _customServerName = string.Empty;
                _customServerUri = string.Empty;
                _customServerAuth = string.Empty;
                _configService.Save();
            }
            ImGui.TreePop();
        }

        return _serverSelectionIndex;
    }

    public void DrawUIDComboForAuthentication(int indexOffset, Authentication item, string serverUri, ILogger? logger = null)
    {
        using (ImRaii.Disabled(_discordOAuthUIDs == null))
        {
            var aliasPairs = _discordOAuthUIDs?.Result?.Select(t => new UIDAliasPair(t.Key, t.Value)).ToList() ?? [new UIDAliasPair(item.UID ?? null, null)];
            var uidComboName = "UID###" + item.CharacterName + item.WorldId + serverUri + indexOffset + aliasPairs.Count;
            DrawCombo(uidComboName, aliasPairs,
                (v) =>
                {
                    if (v is null)
                        return "No UID set";

                    if (!string.IsNullOrEmpty(v.Alias))
                    {
                        return $"{v.UID} ({v.Alias})";
                    }

                    if (string.IsNullOrEmpty(v.UID))
                        return "No UID set";

                    return $"{v.UID}";
                },
                (v) =>
                {
                    if (!string.Equals(v?.UID ?? null, item.UID, StringComparison.Ordinal))
                    {
                        item.UID = v?.UID ?? null;
                        _serverConfigurationManager.Save();
                    }
                },
                aliasPairs.Find(f => string.Equals(f.UID, item.UID, StringComparison.Ordinal)) ?? default);
        }

        if (_discordOAuthUIDs == null)
        {
            AttachToolTip("Use the button above to update your UIDs from the service before you can assign UIDs to characters.");
        }
    }

    public void DrawUnlinkOAuthButton(ServerStorage selectedServer)
    {
        using (ImRaii.Disabled(!CtrlPressed()))
        {
            if (IconTextButton(FontAwesomeIcon.Trash, "Unlink OAuth2 Connection") && UiSharedService.CtrlPressed())
            {
                selectedServer.OAuthToken = null;
                _serverConfigurationManager.Save();
                ResetOAuthTasksState();
            }
        }
        DrawHelpText("Hold CTRL to unlink the current OAuth2 connection.");
    }

    public void DrawUpdateOAuthUIDsButton(ServerStorage selectedServer)
    {
        if (!selectedServer.UseOAuth2)
            return;

        using (ImRaii.Disabled(string.IsNullOrEmpty(selectedServer.OAuthToken)))
        {
            if ((_discordOAuthUIDs == null || _discordOAuthUIDs.IsCompleted)
                && IconTextButton(FontAwesomeIcon.ArrowsSpin, "Update UIDs from Service")
                && !string.IsNullOrEmpty(selectedServer.OAuthToken))
            {
                _discordOAuthUIDs = _serverConfigurationManager.GetUIDsWithDiscordToken(_serverConfigurationManager.CurrentAuthServiceUri, selectedServer.OAuthToken);
            }
        }
        DateTime tokenExpiry = DateTime.MinValue;
        if (!string.IsNullOrEmpty(selectedServer.OAuthToken) && !_oauthTokenExpiry.TryGetValue(selectedServer.OAuthToken, out tokenExpiry))
        {
            try
            {
                var handler = new JwtSecurityTokenHandler();
                var jwt = handler.ReadJwtToken(selectedServer.OAuthToken);
                tokenExpiry = _oauthTokenExpiry[selectedServer.OAuthToken] = jwt.ValidTo;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not parse OAuth token, deleting");
                selectedServer.OAuthToken = null;
                _serverConfigurationManager.Save();
                tokenExpiry = DateTime.MinValue;
            }
        }
        if (string.IsNullOrEmpty(selectedServer.OAuthToken) || tokenExpiry < DateTime.UtcNow)
        {
            ColorTextWrapped("You have no OAuth token or the OAuth token is expired. Please use the Service Configuration to link your OAuth2 account or refresh the token.", ImGuiColors.DalamudRed);
        }
    }

    public Vector2 GetIconButtonSize(FontAwesomeIcon icon)
    {
        using var font = IconFont.Push();
        return ImGuiHelpers.GetButtonSize(icon.ToIconString());
    }

    public Vector2 GetIconSize(FontAwesomeIcon icon)
    {
        using var font = IconFont.Push();
        return ImGui.CalcTextSize(icon.ToIconString());
    }

    public float GetIconTextButtonSize(FontAwesomeIcon icon, string text)
    {
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(icon.ToIconString());

        Vector2 vector2 = ImGui.CalcTextSize(text);
        float num = 3f * ImGuiHelpers.GlobalScale;
        return vector.X + vector2.X + ImGui.GetStyle().FramePadding.X * 2f + num;
    }

    public bool IconButton(FontAwesomeIcon icon, float? height = null)
    {
        string text = icon.ToIconString();

        ImGui.PushID(text);
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(text);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float x = vector.X + ImGui.GetStyle().FramePadding.X * 2f;
        float frameHeight = height ?? ImGui.GetFrameHeight();
        bool result = ImGui.Button(string.Empty, new Vector2(x, frameHeight));
        Vector2 pos = new Vector2(cursorScreenPos.X + ImGui.GetStyle().FramePadding.X,
            cursorScreenPos.Y + (height ?? ImGui.GetFrameHeight()) / 2f - (vector.Y / 2f));
        using (IconFont.Push())
            windowDrawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.PopID();

        return result;
    }

    public void IconText(FontAwesomeIcon icon, uint color)
    {
        FontText(icon.ToIconString(), IconFont, color);
    }

    public void IconText(FontAwesomeIcon icon, Vector4? color = null)
    {
        IconText(icon, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    public bool IconTextButton(FontAwesomeIcon icon, string text, float? width = null, bool isInPopup = false)
    {
        return IconTextButtonInternal(icon, text,
            isInPopup ? ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.PopupBg)) : null,
            width <= 0 ? null : width);
    }

    public IDalamudTextureWrap LoadImage(byte[] imageData)
    {
        return _textureProvider.CreateFromImageAsync(imageData).Result;
    }

    public void LoadLocalization(string languageCode)
    {
        _localization.SetupWithLangCode(languageCode);
        Strings.ToS = new Strings.ToSStrings();
    }

    public static string? GetProfileImageTypeValue(ProfileImageType imageType) => imageType switch
    {
        ProfileImageType.Profile => "profile",
        ProfileImageType.Banner => "banner",
        ProfileImageType.Background => "background",
        _ => null
    };

    public static string GetStageVisibilityString(StageVisibility visibility, bool isGroupOwned) => visibility switch
    {
        StageVisibility.OwnersOnly => isGroupOwned ? "Owner & Moderators" : "Owner",
        StageVisibility.DirectPairs => isGroupOwned ? "Members (no Guests)" : "Direct Pairs",
        StageVisibility.AllPairs => isGroupOwned ? "Members (including Guests)" : "All Pairs",
        StageVisibility.Everyone => "Everyone",
        _ => "(invalid)",
    };

    internal static void DistanceSeparator()
    {
        ImGuiHelpers.ScaledDummy(5);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);
    }

    [LibraryImport("user32")]
    internal static partial short GetKeyState(int nVirtKey);

    internal void ResetOAuthTasksState()
    {
        _discordOAuthCheck = null;
        _discordOAuthGetCts = _discordOAuthGetCts.CancelRecreate();
        _discordOAuthGetCode = null;
        _discordOAuthUIDs = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;

        base.Dispose(disposing);

        UidFont.Dispose();
        GameFont.Dispose();
    }

    private static void CenterWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    [GeneratedRegex(@"^(?:[a-zA-Z]:\\|\/)[\x20-\x7E-[<>:""|?*]]+$", RegexOptions.ECMAScript, 5000)]
    private static partial Regex PathRegex();

    private static void FontText(string text, IFontHandle font, Vector4? color = null)
    {
        FontText(text, font, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    private static void FontText(string text, IFontHandle font, uint color)
    {
        using var pushedFont = font.Push();
        using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    private bool IconTextButtonInternal(FontAwesomeIcon icon, string text, Vector4? defaultColor = null, float? width = null)
    {
        int num = 0;
        if (defaultColor.HasValue)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, defaultColor.Value);
            num++;
        }

        ImGui.PushID(text);
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(icon.ToIconString());
        Vector2 vector2 = ImGui.CalcTextSize(text);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float num2 = 3f * ImGuiHelpers.GlobalScale;
        float x = width ?? vector.X + vector2.X + ImGui.GetStyle().FramePadding.X * 2f + num2;
        float frameHeight = ImGui.GetFrameHeight();
        bool result = ImGui.Button(string.Empty, new Vector2(x, frameHeight));
        Vector2 pos = new Vector2(cursorScreenPos.X + ImGui.GetStyle().FramePadding.X, cursorScreenPos.Y + ImGui.GetStyle().FramePadding.Y);
        using (IconFont.Push())
            windowDrawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), icon.ToIconString());
        Vector2 pos2 = new Vector2(pos.X + vector.X + num2, cursorScreenPos.Y + ImGui.GetStyle().FramePadding.Y);
        windowDrawList.AddText(pos2, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.PopID();
        if (num > 0)
        {
            ImGui.PopStyleColor(num);
        }

        return result;
    }
    public sealed record IconScaleData(Vector2 IconSize, Vector2 NormalizedIconScale, float OffsetX, float IconScaling);
    private record UIDAliasPair(string? UID, string? Alias);

    private static Vector4 HsvToRgb(float h, float s, float v, float a = 1f)
    {
        if (s <= 0f)
            return new Vector4(v, v, v, a);

        h = (h - (float)Math.Floor(h)) * 6f;
        int i = (int)Math.Floor(h);
        float f = h - i;
        float p = v * (1f - s);
        float q = v * (1f - s * f);
        float t = v * (1f - s * (1f - f));

        return i switch
        {
            0 => new Vector4(v, t, p, a),
            1 => new Vector4(q, v, p, a),
            2 => new Vector4(p, v, t, a),
            3 => new Vector4(p, q, v, a),
            4 => new Vector4(t, p, v, a),
            _ => new Vector4(v, p, q, a),
        };
    }

    public static Vector4 ColorRGBWave()
    {
        float time = (float)ImGui.GetTime();
        float hue = (time * 0.25f) % 1.0f;
        var rainbow = HsvToRgb(hue, 1.0f, 1.0f);
        return rainbow;
    }

    private static readonly Vector4[] PlayerSyncLogoPalette =
    [
        new Vector4(0.01f, 0.12f, 0.20f, 1.00f),
        new Vector4(0.10f, 0.28f, 0.40f, 1.00f),
        new Vector4(0.25f, 0.55f, 0.69f, 1.00f),
        //new Vector4(0.45f, 0.76f, 0.87f, 1.00f),
        //new Vector4(0.30f, 0.40f, 0.49f, 1.00f),
        new Vector4(0.01f, 0.12f, 0.20f, 1.00f),
    ];

    public static Vector4 ColorPlayerSyncWave(float cycleDurationSeconds = 6.0f)
    {
        if (cycleDurationSeconds <= 0f)
        {
            cycleDurationSeconds = 6.0f;
        }

        float currentTime = (float)ImGui.GetTime() / cycleDurationSeconds;
        float normalizedTime = currentTime - MathF.Floor(currentTime);

        float palettePosition = normalizedTime * (PlayerSyncLogoPalette.Length - 1);
        int startColorIndex = (int)MathF.Floor(palettePosition);
        int endColorIndex = Math.Min(startColorIndex + 1, PlayerSyncLogoPalette.Length - 1);

        float blendAmount = palettePosition - startColorIndex;
        float smoothedBlendAmount = blendAmount * blendAmount * (3f - (2f * blendAmount));

        return Vector4.Lerp(PlayerSyncLogoPalette[startColorIndex], PlayerSyncLogoPalette[endColorIndex], smoothedBlendAmount);
    }

    public static Vector4 TimePassedIconColor(TimeSpan timepassed, Vector4 fadeColor)
    {
        float seconds = (float)timepassed.TotalSeconds;

        if (seconds <= 15f)
        {
            return fadeColor;
        }

        float timefade = Math.Min((seconds - 15f) / 285f, 1f);
        float alpha = 0.70f - (0.55f * timefade);

        return new Vector4(fadeColor.X, fadeColor.Y, fadeColor.Z, alpha);
    }

    public string LocationToString(int worldId, int territoryId, int wardId, int divisionId, int houseId, int roomId)
    {
        var stringBuilder = new StringBuilder();

        if (worldId == -1)
        {
            stringBuilder.Append("Every World, ");
        }
        else if (worldId >= 0 && _dataManager.GetExcelSheet<Lumina.Excel.Sheets.World>().TryGetRow((uint)worldId, out var worldInfo))
        {
            stringBuilder.Append($"{worldInfo.Name}, ");
        }
        else
        {
            stringBuilder.Append($"World {worldId}, ");
        }

        if (territoryId == -1)
        {
            stringBuilder.Append("Every Zone");
        }
        else if (territoryId >= 0 && _dataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().TryGetRow((uint)territoryId, out var territoryInfo))
        {
            stringBuilder.Append($"{territoryInfo.PlaceName.ValueNullable?.Name}");
        }
        else
        {
            stringBuilder.Append($"Zone {territoryId}");
        }

        if (wardId != -1 || divisionId != -1 || houseId != -1 || roomId != -1)
        {
            if (wardId == -1)
            {
                stringBuilder.Append(", Every Ward");
            }
            else
            {
                stringBuilder.Append($", Ward {wardId}");
            }

            if (divisionId != -1 || houseId != -1 || roomId != -1)
            {
                if (divisionId == -1)
                {
                    stringBuilder.Append(" Main & Subdivision");
                }
                else if (divisionId == 2)
                {
                    stringBuilder.Append(" Subdivision");
                }
                
                if (houseId != -1 || roomId != -1)
                {
                    if (houseId == -1)
                    {
                        stringBuilder.Append(", Every House & Apartment");
                    }
                    else if (houseId >= 1)
                    {
                        stringBuilder.Append($", House {(divisionId == 2 ? houseId + 30 : houseId)}");
                    }

                    if (roomId == -1)
                    {
                        stringBuilder.Append(houseId == 0 ? ", Every Apartment" : ", Every Room");
                    }
                    else if (roomId == 0)
                    {
                        if (houseId == 0)
                        {
                            stringBuilder.Append(", Lobby");
                        }
                    }
                    else
                    {
                        if (houseId == 0)
                        {
                            stringBuilder.Append($", Apartment {roomId}");
                        }
                        else
                        {
                            stringBuilder.Append($", Room {roomId}");
                        }
                    }
                }
            }
        }

        return stringBuilder.ToString();
    }
}