using Dalamud.Game.ClientState.Objects.SubKinds;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace MareSynchronos.Interop.Ipc;

public sealed partial class ExperimentalMusic
{
    private readonly IpcCallerPenumbra _penumbra;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareConfigService _configService;
    private readonly CancellationTokenSource _selectionCancellation = new();
    private readonly CancellationToken _selectionToken;
    private volatile string? _localSong;
    private volatile bool _active;
    private bool _redrawEnabled;

    public bool IsEnabled => _active && _configService.Current is { UseExperimentalRedrawHandler: true, UseExperimentalAudio: true };

    public void CaptureSongOnFramework(ushort index, nint actor, Dictionary<string, HashSet<string>> bindings)
    {
        if (!IsEnabled)
        {
            return;
        }

        // Capture the song before the dance timeline asks for it
        var cue = _penumbra.ResolveGameObjectPath(Cue, index);
        if (Path.IsPathFullyQualified(cue) || Observed(actor))
        {
            var target = _penumbra.ResolveGameObjectPath(Song, index);
            _localSong ??= target;
            SetMusicBinding(bindings, Song, target);
            if (Path.IsPathFullyQualified(cue) && Path.IsPathFullyQualified(target))
            {
                SetMusicBinding(bindings, Cue, cue);
                _logger.LogTrace("[MUSIC] Sender prepared DJ effect and selected song in the same snapshot song: {target}", target);
            }
        }
    }

    public Task<bool> TryReplaceSong(ushort index, nint actor, string? previous, string expected, Guid collection, Guid app)
    {
        if (!IsEnabled)
        {
            return Task.FromResult(false);
        }

        try
        {
            var actual = _penumbra.ResolveGameObjectPath(Song, index);
            _logger.LogTrace("[MUSIC] Receiver swap app: {app} actor: {actor:X} previous: {previous} expected: {expected} resolved: {actual}", app, actor, previous, expected, actual);
            if (SameFile(actual, expected))
            {
                return ReplaceOnFramework(index, actor, previous, actual, collection);
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Receiver could not start the replacement app: {app}", app);
        }

        return Task.FromResult(false);
    }

    private void UpdateSettings()
    {
        bool redraw = _configService.Current.UseExperimentalRedrawHandler;
        bool audio = redraw && _configService.Current.UseExperimentalAudio;
        bool wasActive = _active;
        if (audio && !wasActive && TryEnable())
        {
            _active = true;
            _penumbra.ResourcePathResolved += OnResourcePathResolved;
            _penumbra.ModSettingUpdated += OnModSettingChanged;
            _penumbra.CollectionPathsChanging += OnCollectionPathsChanging;
        }
        else if (!audio && wasActive)
        {
            _active = false;
            _penumbra.ResourcePathResolved -= OnResourcePathResolved;
            _penumbra.ModSettingUpdated -= OnModSettingChanged;
            _penumbra.CollectionPathsChanging -= OnCollectionPathsChanging;
            Disable();
        }

        if (_redrawEnabled != redraw || wasActive != _active)
        {
            _redrawEnabled = redraw;
            _localSong = null;
            Mediator.Publish(new TransientResourceChangedMessage(MareSynchronos.API.Data.Enum.ObjectKind.Player));
        }
    }

    private void ResetMusic()
    {
        _localSong = null;
        if (_active)
        {
            _ = _framework.RunOnFrameworkThread(() =>
            {
                if (_active)
                {
                    ResetOnFramework("zone change or logout");
                }
            });
        }
    }

    private void OnModSettingChanged(ModSettingChange change, Guid collection, string directory)
    {
        if (change is ModSettingChange.Setting or ModSettingChange.EnableState && _localSong != null && IsEnabled)
        {
            _ = _framework.RunOnTick(RefreshExperimentalSong, delayTicks: 1, cancellationToken: _selectionToken);
        }
    }

    private void OnCollectionPathsChanging(Guid collection, IReadOnlyDictionary<string, string>? paths)
    {
        if (paths == null || !paths.ContainsKey(Song))
        {
            CollectionRemovedOnFramework(collection);
        }
    }

    private void OnResourcePathResolved(nint ptr, string gamePath, string filePath)
    {
        if (!gamePath.Equals(Song, StringComparison.OrdinalIgnoreCase) || !IsEnabled)
        {
            return;
        }

        _logger.LogTrace("[MUSIC] DJ sound requested actor: {actor:X} target: {file}", ptr, filePath);
        _ = _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (IsEnabled && _dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(ptr) is IPlayerCharacter player)
            {
                ObserveSongOnFramework(player, filePath);
                if (_localSong == null && _dalamudUtil.GetPlayerCharacter()?.Address == ptr)
                {
                    RefreshExperimentalSong();
                }
            }
        });
    }

    private void RefreshExperimentalSong()
    {
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            var player = _dalamudUtil.GetPlayerCharacter();
            if (player == null || !_penumbra.APIAvailable || _dalamudUtil.IsZoning)
            {
                return;
            }

            var dancing = Observed(player.Address);
            if (!dancing && !Path.IsPathFullyQualified(_penumbra.ResolveGameObjectPath(Cue, player.ObjectIndex)))
            {
                _localSong = null;

                return;
            }

            var target = _penumbra.ResolveGameObjectPath(Song, player.ObjectIndex);
            var previous = _localSong;
            _localSong = target;
            if (previous != null && !SameFile(previous, target))
            {
                _logger.LogTrace("[MUSIC] Sender selection actor: {actor:X} previous: {previous} target: {target}", player.Address, previous, target);
                Mediator.Publish(new TransientResourceChangedMessage(MareSynchronos.API.Data.Enum.ObjectKind.Player));
                if (!dancing)
                {
                    return;
                }

                if (Path.IsPathFullyQualified(target))
                {
                    _ = ReplaceOnFramework(player.ObjectIndex, player.Address, previous, target);
                }
                else
                {
                    StopOnFramework(player.Address, previous);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Unable to resolve the local DJ selection");
        }
    }

    private static void SetMusicBinding(Dictionary<string, HashSet<string>> bindings, string gamePath, string target)
    {
        foreach (var (file, gamePaths) in bindings.Where(entry => entry.Value.Contains(gamePath)).ToArray())
        {
            gamePaths.Remove(gamePath);
            if (gamePaths.Count == 0)
            {
                bindings.Remove(file);
            }
        }

        if (!Path.IsPathFullyQualified(target))
        {
            return;
        }

        if (!bindings.TryGetValue(target, out var paths))
        {
            bindings[target] = paths = [];
        }

        paths.Add(gamePath);
    }
}