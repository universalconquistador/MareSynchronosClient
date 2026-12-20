using MareSynchronos.API.Data.Enum;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Models;
using MareSynchronos.Services.Configuration;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed class PairHandler : DisposableMediatorSubscriberBase
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly EventAggregator _eventAggregator;
    private readonly MareConfigService _configService;

    private GameObjectHandler? _charaHandler;
    private volatile bool _isVisible;

    public PairHandler(ILogger<PairHandler> logger, Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        DalamudUtilService dalamudUtil, MareMediator mediator,
        ServerConfigurationManager serverConfigManager, MareConfigService configService, EventAggregator eventAggregator
        ) : base(logger, mediator)
    {
        Pair = pair;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _dalamudUtil = dalamudUtil;
        _serverConfigManager = serverConfigManager;
        _eventAggregator = eventAggregator;
        _configService = configService;

        Mediator.Subscribe<PenumbraPairResourceLoadMessage>(this, OnPenumbraResourceLoaded);
    }

    public bool IsVisible
    {
        get => _isVisible;
        private set
        {
            if (_isVisible != value)
            {
                VisibleSinceTick = value ? Environment.TickCount64 : 0;
                _isVisible = value;
                string text = _isVisible ? "Player entered visibility range." : "Player left visibility range.";
                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational, text)));
                Mediator.Publish(new RefreshUiMessage());
            }
        }
    }
    public long VisibleSinceTick { get; private set; }
    public bool IsModelReady => IsVisible && (_charaHandler?.ModelReady ?? false);
    public Pair Pair { get; private set; }
    public GameObjectHandler? CharacterHandler => _charaHandler;
    public nint PlayerCharacter => _dalamudUtil.IsOnFrameworkThread && IsVisible && _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out _) ? address : nint.Zero;
    public ulong PlayerCharacterId => _charaHandler?.PlayerCharacterId ?? 0;
    public string? PlayerName { get; private set; }
    public string? PlayerHomeWorld { get; private set; }
    public string? PlayerNameWorld => (string.IsNullOrWhiteSpace(PlayerName) || string.IsNullOrWhiteSpace(PlayerHomeWorld)) ? null : $"{PlayerName}@{PlayerHomeWorld}";
    public ulong ContentId => _charaHandler?.ContentId ?? 0;
    public string PlayerNameHash => Pair.HashedCID;
    public override string ToString()
    {
        return Pair == null ? base.ToString() ?? string.Empty : Pair.UserData.AliasOrUID + ":" + PlayerName + ":" + (IsVisible ? "HasChar" : "NoChar");
    }

    public async Task Initialize(string name, uint homeWorldId, ulong contendId, CancellationToken cancellationToken)
    {
        _charaHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () =>
        {
            _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(contendId, out var address, out _);

            return address;
        }, contendId, cancellationToken).ConfigureAwait(false);
        if (Pair.CachedPlayer != this || cancellationToken.IsCancellationRequested)
        {
            // a disconnect can detach this player while the framework creates its handler
            Interlocked.Exchange(ref _charaHandler, null)?.Dispose();
            return;
        }

        PlayerName = name;
        PlayerHomeWorld = _dalamudUtil.GetWorldName((int)homeWorldId);
        _serverConfigManager.AutoPopulateNoteForUid(Pair.UserData.UID, name);
    }

    public void UpdateVisibility(bool visible)
    {
        IsVisible = visible;
    }

    private void OnPenumbraResourceLoaded(PenumbraPairResourceLoadMessage resourceLoad)
    {
        if (_configService.Current.DebugDisableSoundIndicators || !_dalamudUtil.IsOnFrameworkThread || !IsVisible || resourceLoad.ContentId != Pair.ContendId)
        {
            return;
        }

        if (!Pair.HasSyncedResource(resourceLoad.GamePath, resourceLoad.FilePath))
        {
            return;
        }

        var loadedAt = DateTimeOffset.UtcNow;
        _eventAggregator.RecordResourceLoad(resourceLoad.FileType, new(loadedAt, Pair.UserData.UID, PlayerName, resourceLoad.GamePath));

        switch (resourceLoad.FileType)
        {
            case ResourceFileType.Scd:
                Pair.LastLoadedSoundSinceRedrawTime = loadedAt;
                Pair.LastLoadedSoundSinceRedraw = resourceLoad.FilePath;

                break;

            case ResourceFileType.Avfx:
                Pair.LastLoadedVFXSinceRedrawTime = loadedAt;
                Pair.LastLoadedVFXSinceRedraw = resourceLoad.FilePath;

                break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        Mediator.Publish(new PairOfflineMessage(Pair));

        var name = PlayerName;
        Logger.LogDebug("Disposing {name} ({user})", name, Pair);
        try
        {
            Interlocked.Exchange(ref _charaHandler, null)?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error on disposal of {name}", name);
        }
        finally
        {
            PlayerName = null;
        }
    }
}
