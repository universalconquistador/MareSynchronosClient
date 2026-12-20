using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop;

public sealed unsafe class DisplayCullingManager : IHostedService, IDisposable
{
    private const byte PreferredPriority = 2;

    private readonly ILogger<DisplayCullingManager> _logger;
    private readonly MareConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairManager _pairManager;

    private delegate byte CalculateTargetStatusDelegate(TargetStatusContainer* container);

    [Signature("48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 40 48 8B 35 ?? ?? ?? ?? 48 8B F9 48 8B 49 08 45 33 C0", DetourName = nameof(CalculateTargetStatusDetour))]
    private readonly Hook<CalculateTargetStatusDelegate>? _hook = null;

    public DisplayCullingManager(ILogger<DisplayCullingManager> logger, IGameInteropProvider gameInterop, MareConfigService configService, DalamudUtilService dalamudUtil, PairManager pairManager)
    {
        _logger = logger;
        _configService = configService;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;

        try
        {
            gameInterop.InitializeFromAttributes(this);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not initialize display culling priority hooks!");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _hook.TrySetEnabled(true, _logger);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _hook?.Disable();

        return Task.CompletedTask;
    }

    public void Dispose() => _hook?.Dispose();

    private byte CalculateTargetStatusDetour(TargetStatusContainer* container)
    {
        // The game recalculates this priority each sweep
        var priority = _hook!.Original(container);
        if (priority <= PreferredPriority)
        {
            return priority;
        }

        var character = container->OwnerObject;
        if (character == null || character->GameObject.ObjectKind != ObjectKind.Pc || character->GameObject.ObjectIndex >= 200)
        {
            return priority;
        }

        var ident = _dalamudUtil.GetVisiblePlayerIdentOnFramework(character->ContentId);
        if (ident == null || !_pairManager.TryGetPairByIdent(ident, out var pair) || pair == null)
        {
            return priority;
        }

        bool prioritizeDirectPair = _configService.Current.PreventGameCullingOfDirectPairs && pair.IsDirectlyPaired;

        return prioritizeDirectPair || _pairManager.IsDj(pair) ? PreferredPriority : priority;
    }
}