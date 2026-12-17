using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;

namespace PlayerSync.Interop.Mitigations;

/// <summary>
/// Skip a draw when its pixel shader requires an unbound constant buffer. The renderer dereferences that buffer while packing the draw, but its callers already handle failure.
/// This can happen when we need a skin mtrl for the shkp but it has failed to load.
/// </summary>
public sealed unsafe class ShaderBufferGuard : IHostedService, IDisposable
{
    private delegate byte PrepareDrawDelegate(byte* context, nint draw);

    private readonly ILogger<ShaderBufferGuard> _logger;
    private readonly MareConfigService _configService;
    private long _caughtCount;
    private long _nextLogTickMs;

    // 2026.11.25.0000.0000: PrepareDraw (+0x23C620) calls the resource packer (+0x23CB80).
    [Signature("48 89 5C 24 10 48 89 6C 24 18 56 57 41 57 48 83 EC 30 48 8B 81 58 08 00 00", DetourName = nameof(PrepareDrawDetour))]
    private readonly Hook<PrepareDrawDelegate>? _hook;

    public ShaderBufferGuard(ILogger<ShaderBufferGuard> logger, IGameInteropProvider gameInteropProvider, ISigScanner sigScanner, MareConfigService configService)
    {
        _logger = logger;
        _configService = configService;
        try
        {
            gameInteropProvider.InitializeFromAttributes(this);
            if (_hook != null && HasExpectedLayout(_hook.Address, sigScanner))
            {
                _logger.LogInformation("ShaderBufferGuard resolved at 0x{Address:X}.", _hook.Address);

                return;
            }

            _logger.LogWarning("ShaderBufferGuard is inactive. The renderer signature or shader layout has changed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ShaderBufferGuard could not initialize and is inactive.");
        }

        _hook?.Dispose();
        _hook = null;
    }

    // A matching prologue alone cannot verify the offsets below. Check the original code from shader selection through the constant-buffer loop once, before enabling the hook.
    private static bool HasExpectedLayout(nint address, ISigScanner sigScanner)
    {
        const int start = 0x78;
        const int end = 0x5CD;
        const string expectedHash = "20DAA6C9B2D1070749A2775336A7768D88965943FB09356B9FF6780E673FE2D5";

        var offset = address - sigScanner.Module.BaseAddress - sigScanner.TextSectionOffset;
        if (offset < 0 || offset + end > sigScanner.TextSectionSize)
        {
            return false;
        }

        var code = new ReadOnlySpan<byte>((byte*)sigScanner.TextSectionBase + offset + start, end - start);

        return string.Equals(Convert.ToHexString(SHA256.HashData(code)), expectedHash, StringComparison.Ordinal);
    }

    private byte PrepareDrawDetour(byte* context, nint draw)
    {
        var shader = GetPixelShader(context);
        if (shader != null && shader->ConstantBuffers != null)
        {
            // The context holds 256 buffer pointers at 0x940, followed by samplers at 0x1140.
            var buffers = (nint*)(context + 0x940);
            foreach (ref readonly var entry in shader->ConstantBuffersSpan)
            {
                if (entry.Id < 256 && buffers[entry.Id] == 0)
                {
                    LogMissingBuffer(entry.Id);

                    return 0;
                }
            }
        }

        return _hook!.Original(context, draw);
    }

    private static PVShader* GetPixelShader(byte* context)
    {
        var node = *(byte**)(context + 0x8B8);
        if (node == null)
        {
            return *(PVShader**)(context + 0x880);
        }

        // A shader node overrides the direct binding. Its runtime pass table is inline and differs from the ShaderNode layout in ClientStructs.
        var package = *(ShaderPackage**)node;
        if (package == null)
        {
            return null;
        }

        int pass = context[0x0B] & 0x0F;
        var remap = *(int**)((byte*)package + 0x170);
        if (remap != null)
        {
            pass = remap[pass];
        }

        if ((uint)pass >= 0x18)
        {
            return null;
        }

        int index = (sbyte)node[8 + pass];
        if (index < 0 || index >= node[0x20])
        {
            return null;
        }

        var shaderIndex = *(ushort*)(node + 0x2A + index * 8);
        ref var shaders = ref package->PixelShaders.Vector;
        if (shaders.First == null || shaderIndex >= shaders.Last - shaders.First)
        {
            return null;
        }

        return (PVShader*)shaders.First[shaderIndex].Value;
    }

    private void LogMissingBuffer(uint id)
    {
        var count = Interlocked.Increment(ref _caughtCount);
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _nextLogTickMs);
        if (now >= next && Interlocked.CompareExchange(ref _nextLogTickMs, now + 5000, next) == next)
        {
            _logger.LogWarning("Skipped a draw with missing pixel shader constant buffer 0x{BufferId:X} (total skipped: {Count}).", id, count);
        }
    }

    public bool? IsEnabled => _hook?.IsEnabled;

    public bool TrySetEnabled(bool enabled) => _hook.TrySetEnabled(enabled, _logger);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        TrySetEnabled(_configService.Current.EnableShaderBufferGuard);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _hook?.Disable();

        return Task.CompletedTask;
    }

    public void Dispose() => _hook?.Dispose();
}