using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace PlayerSync.Interop.Mitigations;

/// <summary>
/// Reject animations with no resource handle before the game links them into the pending queue.
/// </summary>
public sealed unsafe class AnimationQueueGuard : IHostedService, IDisposable
{
    private delegate nint InsertAnimationDelegate(nint tree, nint position, nint nodeAddress);

    [StructLayout(LayoutKind.Explicit, Size = 0x48)]
    private struct AnimationNode
    {
        [FieldOffset(0x20)] public ulong Key;
        [FieldOffset(0x38)] public int Type;
        [FieldOffset(0x40)] public nint Handle;
    }

    private readonly ILogger<AnimationQueueGuard> _logger;
    private readonly MareConfigService _configService;
    private long _caughtCount;
    private long _nextLogTickMs;

    // 2026.11.25.0000.0000: all pending requests call InsertNode at +0x438A05.
    // Its only other caller (+0x43D87B) promotes a successfully loaded animation to the active tree.
    [Signature("E8 ?? ?? ?? ?? 0F 10 44 24 50 8B 44 24 48 48 8B B4 24 D8 02 00 00", DetourName = nameof(InsertAnimationDetour))]
    private readonly Hook<InsertAnimationDelegate>? _hook;

    // The animation node pool uses its own free routine (+0x95130).
    [Signature("E8 ?? ?? ?? ?? 48 8B FB EB 59 48 8B 47 10 44 38 68 19 74 28")]
    private readonly delegate* unmanaged<void*, uint, uint, void> _freeNode = null;

    public AnimationQueueGuard(ILogger<AnimationQueueGuard> logger, IGameInteropProvider gameInterop, ISigScanner sigScanner, MareConfigService configService)
    {
        _logger = logger;
        _configService = configService;
        try
        {
            gameInterop.InitializeFromAttributes(this);
            var game = sigScanner.Module.BaseAddress;
            // Verify both callers, including node layout and ownership, before intercepting their shared helper.
            if (_hook != null && _hook.Address == game + 0x46FDC0 && (nint)_freeNode == game + 0x95130
                && MitigationUtils.MatchesCode(sigScanner, game + 0x4387B9, 0x27C, "12A61EC637D189810D9596FE1081820CF6FA82EB44DBFCA585E4FFBA11029C42")
                && MitigationUtils.MatchesCode(sigScanner, game + 0x43D729, 0x2C4, "E9459F4E05562EFE4C88FE9EBB77738ABDCBB87F4E4CB76B9B1DF254401EC7D6")
                && MitigationUtils.MatchesCode(sigScanner, _hook.Address, 0x27D, "4B96A7F921F3EBDA57404FA08FB92B8E2CEF50A5A1EDBD78ED37414E7B97CC66")
                && MitigationUtils.MatchesCode(sigScanner, (nint)_freeNode, 0xA0, "EF5F19103D16A38B450B67C47AB6598AD19C55DE928C17F2A8D1C517E9327322"))
            {
                _logger.LogInformation("AnimationQueueGuard resolved at 0x{Address:X}.", _hook.Address);

                return;
            }

            _logger.LogWarning("AnimationQueueGuard is inactive. The animation queue layout or cleanup code has changed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AnimationQueueGuard could not initialize and is inactive.");
        }

        _hook?.Dispose();
        _hook = null;
    }

    private nint InsertAnimationDetour(nint tree, nint position, nint nodeAddress)
    {
        var node = (AnimationNode*)nodeAddress;
        if (node->Handle != 0)
        {
            return _hook!.Original(tree, position, nodeAddress);
        }

        // Both callers discard the return value. The node is still unlinked, so only the allocation needs freeing.
        var key = node->Key;
        var type = node->Type;
        _freeNode(node, (uint)sizeof(AnimationNode), 0xCB);

        var count = Interlocked.Increment(ref _caughtCount);
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _nextLogTickMs);
        if (now >= next && Interlocked.CompareExchange(ref _nextLogTickMs, now + 5000, next) == next)
        {
            // Only the pending tree (CharacterBase + 0x8E8) can receive a null handle.
            _logger.LogWarning("Rejected an animation with a null handle for character 0x{Character:X}, key 0x{Key:X}, type {Type} (total rejected: {Count}).",
                tree - 0x8E8, key, type, count);
        }

        return 0;
    }

    public bool? IsEnabled => _hook?.IsEnabled;

    public bool TrySetEnabled(bool enabled) => _hook.TrySetEnabled(enabled, _logger);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        TrySetEnabled(_configService.Current.EnableAnimationQueueGuard);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _hook?.Disable();

        return Task.CompletedTask;
    }

    public void Dispose() => _hook?.Dispose();
}
