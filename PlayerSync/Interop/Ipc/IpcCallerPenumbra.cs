using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Luna;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Models;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerPenumbra : DisposableMediatorSubscriberBase, IIpcCaller
{
    private const string PluginName = "Penumbra";
    private volatile bool _pluginAvailable;
    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareMediator _mareMediator;
    private readonly MareConfigService _configService;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private bool _shownPenumbraUnavailable = false;
    private string? _penumbraModDirectory;
    public string? ModDirectory
    {
        get => _penumbraModDirectory;
        private set
        {
            if (!string.Equals(_penumbraModDirectory, value, StringComparison.Ordinal))
            {
                _penumbraModDirectory = value;
                _mareMediator.Publish(new PenumbraDirectoryChangedMessage(_penumbraModDirectory));
            }
        }
    }

    private readonly EventSubscriber _penumbraDispose;
    private readonly EventSubscriber<nint, string, string> _penumbraGameObjectResourcePathResolved;
    private readonly EventSubscriber _penumbraInit;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> _penumbraModSettingChanged;
    private readonly EventSubscriber<nint, int> _penumbraObjectIsRedrawn;
    private readonly EventSubscriber<nint, Guid, nint> _createdCharacterBase;
    private readonly GetCollectionForObject _actorCollection;
    private readonly AddTemporaryMod _penumbraAddTemporaryMod;
    private readonly AssignTemporaryCollection _penumbraAssignTemporaryCollection;
    private readonly ConvertTextureFile _penumbraConvertTextureFile;
    private readonly CreateTemporaryCollection _penumbraCreateNamedTemporaryCollection;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetPlayerMetaManipulations _penumbraGetMetaManipulations;
    private readonly RedrawObject _penumbraRedraw;
    private readonly DeleteTemporaryCollection _penumbraRemoveTemporaryCollection;
    private readonly RemoveTemporaryMod _penumbraRemoveTemporaryMod;
    private readonly GetModDirectory _penumbraResolveModDir;
    private readonly GetModPath _penumbraGetModPath;
    private readonly GetModList _penumbraGetModList;
    private readonly ResolvePlayerPathsAsync _penumbraResolvePaths;
    private readonly ResolvePath _resolveCollectionPath;
    private readonly GetGameObjectResourcePaths _penumbraResourcePaths;
    private readonly ResolveGameObjectPath _resolveGameObjectPath;
    private Func<nint, nint>? _actorFromDrawObject;

    public IpcCallerPenumbra(ILogger<IpcCallerPenumbra> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, MareMediator mareMediator,
        MareConfigService configService, PerformanceConfigurationManager performanceConfigurationManager) : base(logger, mareMediator)
    {
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _mareMediator = mareMediator;
        _configService = configService;
        _performanceConfigurationManager = performanceConfigurationManager;
        _penumbraInit = Initialized.Subscriber(pi, PenumbraInit);
        _penumbraDispose = Disposed.Subscriber(pi, PenumbraDispose);
        _penumbraResolveModDir = new GetModDirectory(pi);
        _penumbraGetModList = new GetModList(pi);
        _penumbraGetModPath = new GetModPath(pi);
        _penumbraRedraw = new RedrawObject(pi);
        _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pi, RedrawEvent);
        _createdCharacterBase = CreatedCharacterBase.Subscriber(pi, (actor, collection, draw) =>
            Logger.LogTrace("[REDRAW] observed Penumbra.CreatedCharacterBase actor: {actor:X} collection: {collection} draw: {draw:X}", actor, collection, draw));
        _actorCollection = new(pi);
        _penumbraGetMetaManipulations = new GetPlayerMetaManipulations(pi);
        _penumbraRemoveTemporaryMod = new RemoveTemporaryMod(pi);
        _penumbraAddTemporaryMod = new AddTemporaryMod(pi);
        _penumbraCreateNamedTemporaryCollection = new CreateTemporaryCollection(pi);
        _penumbraRemoveTemporaryCollection = new DeleteTemporaryCollection(pi);
        _penumbraAssignTemporaryCollection = new AssignTemporaryCollection(pi);
        _penumbraResolvePaths = new ResolvePlayerPathsAsync(pi);
        _resolveCollectionPath = new ResolvePath(pi);
        _penumbraEnabled = new GetEnabledState(pi);
        _penumbraModSettingChanged = ModSettingChanged.Subscriber(pi, (change, collection, directory, inherited) =>
        {
            Logger.LogTrace("[REDRAW] Penumbra.ModSettingChanged type: {change} collection: {collection} mod: {directory} inherited: {inherited}", change, collection, directory, inherited);
            _mareMediator.Publish(new PenumbraCollectionChangedMessage(collection));
            if (change == ModSettingChange.EnableState)
            {
                _mareMediator.Publish(new PenumbraModSettingChangedMessage());
            }
            else if (change == ModSettingChange.Setting || (change == ModSettingChange.TemporarySetting && _configService.Current.IncludeTemporaryPenumbraSettings))
            {
                _mareMediator.Publish(new PenumbraModOptionChangedMessage());
            }
        });
        _penumbraConvertTextureFile = new ConvertTextureFile(pi);
        _penumbraResourcePaths = new GetGameObjectResourcePaths(pi);
        _resolveGameObjectPath = new ResolveGameObjectPath(pi);
        _penumbraGameObjectResourcePathResolved = GameObjectResourcePathResolved.Subscriber(pi, ResourceLoaded);

        _pi.ActivePluginsChanged += UpdatePluginState;
        UpdatePluginState();
        CheckAPI();
        CheckModDirectory();

        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, (msg) =>
        {
            Logger.LogTrace("[REDRAW] request Penumbra.RedrawObject origin: mediator index: {index} mode: AfterGPose", msg.Character.ObjectIndex);
            _penumbraRedraw.Invoke(msg.Character.ObjectIndex, RedrawType.AfterGPose);
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, (msg) => _shownPenumbraUnavailable = false);
    }

    public bool APIAvailable { get; private set; } = false;
    public string Description => "Runtime mod loader and manager.";
    public string RepoUrl => "https://raw.githubusercontent.com/Ottermandias/SeaOfStars/main/repo.json";

    private void UpdatePluginState(IActivePluginsChangedEventArgs? args = null)
    {
        if (args == null || IIpcCaller.IsPluginChange(_pi, args, PluginName))
        {
            _pluginAvailable = IIpcCaller.IsPluginLoaded(_pi, PluginName, new Version(1, 2, 0, 22));
        }
    }

    public void CheckAPI()
    {
        try
        {
            APIAvailable = _pluginAvailable && _penumbraEnabled.Invoke();
        }
        catch
        {
            APIAvailable = false;
        }

        if (APIAvailable)
        {
            _shownPenumbraUnavailable = false;
        }
        else if (!_shownPenumbraUnavailable)
        {
            _shownPenumbraUnavailable = true;
            _mareMediator.Publish(new NotificationMessage("Penumbra inactive",
                "Your Penumbra installation is not active or out of date. Update Penumbra and/or the Enable Mods setting in Penumbra to continue to use PlayerSync. If you just updated Penumbra, ignore this message.",
                NotificationType.Error));
        }
    }

    public IReadOnlyDictionary<string, string> GetMods()
    {
        if (!APIAvailable) return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            return _penumbraGetModList.Invoke();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not read the Penumbra mod list");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public void CheckModDirectory()
    {
        string? modDirectory;
        try
        {
            modDirectory = _penumbraResolveModDir.Invoke();
        }
        catch (IpcNotReadyError)
        {
            modDirectory = null;
        }

        ModDirectory = modDirectory?.ToLowerInvariant() ?? string.Empty;
    }

    protected override void Dispose(bool disposing)
    {
        _pi.ActivePluginsChanged -= UpdatePluginState;
        base.Dispose(disposing);

        //_redrawManager.Cancel();

        _createdCharacterBase.Dispose();
        _penumbraModSettingChanged.Dispose();
        _penumbraGameObjectResourcePathResolved.Dispose();
        _penumbraDispose.Dispose();
        _penumbraInit.Dispose();
        _penumbraObjectIsRedrawn.Dispose();
    }

    public Guid? AssignTemporaryCollection(ILogger logger, Guid collName, int idx)
    {
        if (!APIAvailable)
        {
            return null;
        }

        var retAssign = _penumbraAssignTemporaryCollection.Invoke(collName, idx, forceAssignment: true);
        logger.LogTrace("[REDRAW] Assigning Temp Collection {collName} to index {idx}, success: {ret}", collName, idx, retAssign);

        return collName;
    }

    public bool AssignTemporaryCollectionOnFramework(Guid collId, ushort index)
    {
        _dalamudUtil.EnsureIsOnFramework();

        return APIAvailable && _penumbraAssignTemporaryCollection.Invoke(collId, index, forceAssignment: true) == PenumbraApiEc.Success;
    }

    public async Task ConvertTextureFiles(ILogger logger, Dictionary<string, string[]> textures, IProgress<(string, int)> progress, CancellationToken token)
    {
        if (!APIAvailable) return;

        _mareMediator.Publish(new HaltScanMessage(nameof(ConvertTextureFiles)));
        int currentTexture = 0;
        foreach (var texture in textures)
        {
            if (token.IsCancellationRequested) break;

            progress.Report((texture.Key, ++currentTexture));

            logger.LogInformation("Converting Texture {path} to {type}", texture.Key, TextureType.Bc7Tex);
            var convertTask = _penumbraConvertTextureFile.Invoke(texture.Key, texture.Key, TextureType.Bc7Tex, mipMaps: true);
            await convertTask.ConfigureAwait(false);
            if (convertTask.IsCompletedSuccessfully && texture.Value.Any())
            {
                foreach (var duplicatedTexture in texture.Value)
                {
                    logger.LogInformation("Migrating duplicate {dup}", duplicatedTexture);
                    try
                    {
                        File.Copy(texture.Key, duplicatedTexture, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to copy duplicate {dup}", duplicatedTexture);
                    }
                }
            }
        }
        _mareMediator.Publish(new ResumeScanMessage(nameof(ConvertTextureFiles)));

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var player = _dalamudUtil.GetPlayerCharacter();
            if (player != null)
            {
                logger.LogTrace("[REDRAW] request Penumbra.RedrawObject origin: texture-conversion index: {index}", player.ObjectIndex);
                _penumbraRedraw.Invoke(player.ObjectIndex, setting: RedrawType.Redraw);
            }
        }).ConfigureAwait(false);
    }

    public async Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        if (!APIAvailable) return Guid.Empty;

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var collectionName = $"Mare_{uid}";

            // New requirement in API6: provide an identity string.
            var identity = "PlayerSync";

            var ec = _penumbraCreateNamedTemporaryCollection.Invoke(identity, collectionName, out var collId);

            if (ec != PenumbraApiEc.Success || collId == Guid.Empty)
            {
                logger.LogError("CreateTemporaryCollection failed: {Ec} (identity: {Identity}, name: {Name})",
                    ec, identity, collectionName);
                return Guid.Empty;
            }

            logger.LogTrace("Created Temp Collection {Name}, GUID: {Id}", collectionName, collId);
            return collId;
        }).ConfigureAwait(false);
    }

    public Guid CreateTemporaryCollectionOnFramework(ILogger logger, string uid)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable)
        {
            return Guid.Empty;
        }
        var ec = _penumbraCreateNamedTemporaryCollection.Invoke("PlayerSync", $"Mare_{uid}", out var collId);
        if (ec != PenumbraApiEc.Success || collId == Guid.Empty)
        {
            logger.LogError("CreateTemporaryCollection failed: {Ec} for {Uid}", ec, uid);

            return Guid.Empty;
        }

        return collId;
    }

    public Dictionary<string, HashSet<string>>? GetCharacterDataOnFramework(ushort index)
    {
        _dalamudUtil.EnsureIsOnFramework();

        return APIAvailable ? _penumbraResourcePaths.Invoke(index).FirstOrDefault() : null;
    }

    public nint GetActorFromDrawObject(nint drawObject)
    {
        var resolve = _actorFromDrawObject ??= new GetGameObjectFromDrawObjectFunc(_pi).Invoke();

        return resolve(drawObject);
    }

    public string ResolveGameObjectPath(string gamePath, ushort index)
    {
        return _resolveGameObjectPath.Invoke(gamePath, index);
    }

    public Guid? GetCollectionOnFramework(ushort index)
    {
        var (valid, _, effective) = _actorCollection.Invoke(index);

        return valid ? effective.Id : null;
    }

    public bool UsesCollectionOnFramework(ushort index, Guid collection)
    {
        return GetCollectionOnFramework(index) == collection;
    }

    public string ResolveCollectionPath(Guid collection, string gamePath)
    {
        var result = _resolveCollectionPath.Invoke(collection, gamePath, out var resolved);

        return result == PenumbraApiEc.Success && resolved != null ? resolved : throw new InvalidOperationException($"Could not resolve {gamePath} in collection {collection} ({result})");
    }

    public string GetMetaManipulationsOnFramework()
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        try
        {
            return _penumbraGetMetaManipulations.Invoke();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Penumbra IPC failed!");

            return string.Empty;
        }
    }

    public unsafe bool RedrawOnFramework(ILogger logger, Guid applicationId, nint address)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable || _dalamudUtil.IsZoning || address == nint.Zero)
        {
            logger.LogTrace("[REDRAW] skipped Penumbra.RedrawObject app: {app} api: {api} zoning: {zoning} actor: {actor:X}", applicationId, APIAvailable, _dalamudUtil.IsZoning, address);

            return false;
        }

        var chara = (Character*)address;
        var idx = chara->ObjectIndex;
        logger.LogTrace("[REDRAW] request Penumbra.RedrawObject app: {app} index: {index} actor: {actor:X}", applicationId, idx, address);
        _penumbraRedraw!.Invoke(idx, setting: RedrawType.Redraw);
        return true;
    }

    public bool RemoveTemporaryCollectionOnFramework(ILogger logger, Guid applicationId, Guid collId)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable || collId == Guid.Empty)
        {
            return false;
        }

        var result = _penumbraRemoveTemporaryCollection.Invoke(collId);
        logger.LogTrace("[{applicationId}] RemoveTemporaryCollection: {result}", applicationId, result);

        return result is PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing;
    }

    public bool SetPairAppearanceOnFramework(Guid app, Guid collection, string uid, Dictionary<string, string> paths, string metadata, bool clearingMetadata)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable)
        {
            return false;
        }

        var key = $"PS_{uid}";
        // Penumbra uses the new mod's manipulation count to decide whether to invalidate metadata. Remove the old registration first when its last manipulation goes away
        bool empty = paths.Count == 0 && metadata.Length == 0;
        if (empty || clearingMetadata)
        {
            var removed = _penumbraRemoveTemporaryMod.Invoke(key, collection, 0);
            if (removed is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            {
                return false;
            }

            if (empty)
            {
                return true;
            }
        }

        var result = _penumbraAddTemporaryMod.Invoke(key, collection, paths, metadata, 0);
        Logger.LogTrace("[REDRAW] app: {app} registered pair appearance uid: {uid} files: {files} result: {result}", app, uid, paths.Count, result);

        return result == PenumbraApiEc.Success;
    }

    public void SetTemporaryModsOnFramework(ILogger logger, Guid applicationId, Guid collId, Dictionary<string, string> modPaths, string? uid = null)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!APIAvailable)
        {
            return;
        }
        string modKey = uid == null ? "MareChara_Files" : $"PS_{uid}_Files";
        var result = _penumbraRemoveTemporaryMod.Invoke(modKey, collId, 0);
        logger.LogTrace("[REDRAW] remove temp files app: {app} collection: {collection} key: {key} result: {result}", applicationId, collId, modKey, result);
        if (modPaths.Count > 0)
        {
            result = _penumbraAddTemporaryMod.Invoke(modKey, collId, modPaths, string.Empty, 0);
            logger.LogTrace("[REDRAW] add temp files app: {app} collection: {collection} count: {count} result: {result}", applicationId, collId, modPaths.Count, result);
        }
        logger.LogTrace("[{applicationId}] Setting temp files mod for {collId}, Success: {result}", applicationId, collId, result);
    }

    public async Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
    {
        return await _penumbraResolvePaths.Invoke(forward, reverse).ConfigureAwait(false);
    }

    public void SetManipulationDataOnFramework(ILogger logger, Guid applicationId, Guid collId, string manipulationData, string? uid = null)
    {
        if (!APIAvailable)
        {
            return;
        }

        string modKey = uid == null ? "MareChara_Meta" : $"PS_{uid}_Meta";

        var result = string.IsNullOrEmpty(manipulationData) ? _penumbraRemoveTemporaryMod.Invoke(modKey, collId, 0) : _penumbraAddTemporaryMod.Invoke(modKey, collId, [], manipulationData, 0);
        logger.LogTrace("[REDRAW] temp metadata app: {app} collection: {collection} key: {key} operation: {operation} result: {result}",
            applicationId, collId, modKey, string.IsNullOrEmpty(manipulationData) ? "remove" : "add", result);
    }

    private void RedrawEvent(IntPtr objectAddress, int objectTableIndex)
    {
        Logger.LogTrace("[REDRAW] observed Penumbra.GameObjectRedrawn index: {index} actor: {actor:X}", objectTableIndex, objectAddress);
        _mareMediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex, false));
    }

    private void ResourceLoaded(IntPtr ptr, string gamePath, string filePath)
    {
        if (ptr == IntPtr.Zero)
        {
            return;
        }

        if (string.Compare(gamePath, filePath, ignoreCase: true, System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            return;
        }

        _mareMediator.Publish(new PenumbraResourceLoadMessage(ptr, gamePath, filePath));

        ResourceFileType fileType;
        if (gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
        {
            fileType = ResourceFileType.Scd;
            if (Logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace) && _performanceConfigurationManager.IsDjSound(gamePath)) // Only check filenames here for the resource trace
            {
                Logger.LogTrace("[MUSIC] Sound resource actor: {actor:X} path: {path} file: {file}", ptr, gamePath, filePath);
            }
        }
        else if (gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
        {
            fileType = ResourceFileType.Avfx;
        }
        else
        {
            return;
        }

        if (MatchesResourcePath(gamePath, filePath)) // not modded
        {
            return;
        }

        _ = _dalamudUtil.RunOnFrameworkThread(() =>
        {
            ulong contentId = _dalamudUtil.GetContentIdForObjectAddressOnFramework(ptr);
            if (contentId != 0)
            {
                _mareMediator.Publish(new PenumbraPairResourceLoadMessage(contentId, gamePath, filePath, fileType));
            }
        });
    }

    public static bool MatchesResourcePath(string path, string filePath)
    {
        // Penumbra can prefix even an unchanged game path with |collection data|
        var resolved = filePath.AsSpan(filePath.LastIndexOf('|') + 1);
        if (resolved.Length != path.Length)
        {
            return false;
        }

        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == resolved[i] || (path[i] is '/' or '\\' && resolved[i] is '/' or '\\'))
            {
                continue;
            }

            if (char.ToUpperInvariant(path[i]) != char.ToUpperInvariant(resolved[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void PenumbraDispose()
    {
        APIAvailable = false;
        _actorFromDrawObject = null;
        ModDirectory = string.Empty;
        _mareMediator.Publish(new PenumbraDisposedMessage());
    }

    private void PenumbraInit()
    {
        APIAvailable = true;
        ModDirectory = _penumbraResolveModDir.Invoke();
        _mareMediator.Publish(new PenumbraInitializedMessage());
        Logger.LogTrace("[REDRAW] request Penumbra.RedrawObject origin: PenumbraInit index: 0");
        _penumbraRedraw!.Invoke(0, setting: RedrawType.Redraw);
    }
}
