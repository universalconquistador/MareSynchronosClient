using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.Graphics.Vfx;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Text;

namespace PlayerSync.Interop.Mitigations;

// As the story goes, some mods have emitters with god particles, particles that fear no end, a limitless lifetime of effects. The game, however, only reserves 25MiB for these VFX and chunks 
// it up, and when there are no more slots, VFX starts to return null during draw frames and all of the VFX dissapear. Apricots here are not the forbidden fruit, but we must respect them.

public sealed unsafe partial class VfxPoolGuard : MediatorSubscriberBase, IHostedService
{
    private const int BlockSize = 0x500;
    private const int SharedMethodIndex = 13;

    // Resolve field offsets once. Taking a field address on a stale pointer can fault before ReadProcessMemory runs
    private static readonly nint SlotCountOffset = Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.SlotCount));
    private static readonly nint SlotsOffset = Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.VfxResourceInstances));
    private static readonly nint SceneResourceOffset = Marshal.OffsetOf<VfxObject>(nameof(VfxObject.VfxResourceInstance)) - sizeof(DrawObject);
    private static readonly nint ActorResourceOffset = Marshal.OffsetOf<ActorEffect>(nameof(ActorEffect.Resource));
    private static readonly nint GearInstanceIdOffset = Marshal.OffsetOf<GearEffect>(nameof(GearEffect.InstanceId));
    private static readonly nint ResourceObjectOffset = Marshal.OffsetOf<VfxResourceInstance>(nameof(VfxResourceInstance.VfxResourceObject));
    private static readonly nint ResourceHandleOffset = Marshal.OffsetOf<VfxResourceObject>(nameof(VfxResourceObject.ApricotResourceHandle));

    private readonly PairManager _pairManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcCallerPenumbra _penumbra;
    private readonly MareConfigService _configService;
    private long _nextCheck;
    private string? _lastLocalEffect;

    // Apricot computes allocated bytes as (capacity - free) * 0x500
    [Signature("8B 05 ?? ?? ?? ?? 2B 05 ?? ?? ?? ?? 8D 04 80 C1 E0 08 C3", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _capacity = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 07 48 8D 87 4C 02 00 00 4C 89 A7 28 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _instanceTable = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 45 33 F6 48 8D 0D ?? ?? ?? ?? 48 89 03 4C 89 B3 F8 03 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _quadTable = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 B3 B8 01 00 00 48 89 03 48 8D 05 ?? ?? ?? ?? 48 89 83 B0 01 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _actorListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 87 90 00 00 00 48 8D 05 ?? ?? ?? ?? 66 C7 87 4C 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _sceneListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 AF A0 00 00 00 48 89 87 C0 00 00 00 48 89 AF A8 00 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _gearListener = 0;

    public VfxPoolGuard(ILogger<VfxPoolGuard> logger, MareMediator mediator, IGameInteropProvider interop, PairManager pairManager,
        DalamudUtilService dalamudUtil, IpcCallerPenumbra penumbra, MareConfigService configService)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        _dalamudUtil = dalamudUtil;
        _penumbra = penumbra;
        _configService = configService;
        interop.InitializeFromAttributes(this);
    }

    public bool? IsEnabled { get; private set; }
    public string? PoolUsageText { get; private set; }

    public bool TrySetEnabled(bool enabled)
    {
        if (!IsEnabled.HasValue)
        {
            return false;
        }

        if (IsEnabled == enabled)
        {
            return true;
        }

        if (enabled)
        {
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CheckPool());
        }
        else
        {
            Mediator.Unsubscribe<DelayedFrameworkUpdateMessage>(this);
            _nextCheck = 0;
            PoolUsageText = null;
            _lastLocalEffect = null;
        }

        IsEnabled = enabled;

        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_capacity != 0 && _instanceTable != 0 && _quadTable - _instanceTable == 0x34A8 && _actorListener != 0 && _sceneListener != 0 && _gearListener != 0)
        {
            IsEnabled = false;
            TrySetEnabled(_configService.Current.EnableVfxPoolGuard);
        }
        else
        {
            Logger.LogWarning("VFX pool guard is inactive because the Apricot layout could not be verified");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        TrySetEnabled(false);
        IsEnabled = null;

        return Task.CompletedTask;
    }

    private void CheckPool() // we dive into the pool, feet first, to go find our slots
    {
        long now = Environment.TickCount64;
        if (now < _nextCheck)
        {
            return;
        }

        _nextCheck = now + 10_000; // we only check ever 10s or so
        var header = (ApricotPool*)(_capacity - ApricotPool.CapacityOffset);
        int capacity = header->Capacity;
        int free = header->Free;
        nint pool = header->Blocks;
        bool validPool = capacity > 0 && pool != 0 && free >= 0 && free <= capacity;
        PoolUsageText = validPool ? $"{capacity - free:N0} / {capacity:N0} blocks ({(capacity - free) / (double)capacity:P1})" : null;

        // At 95% utilization at most one twentieth of the blocks are free
        if (!validPool || free > capacity / 20 || !_penumbra.APIAvailable)
        {
            _lastLocalEffect = null;

            return;
        }

        var counts = new Dictionary<(nint Actor, string File), int>();
        foreach (var (instance, blocks) in CountBlocks(pool, capacity))
        {
            var root = (ApricotBlock*)instance;
            nint address = root->Listener;
            if (address == 0)
            {
                continue;
            }

            // If a listener was released during the scan, the remaining actors cannot be ranked reliably
            var listener = Read<ApricotListener>(address);
            if (listener.VTable == 0)
            {
                return;
            }

            var (actor, resource) = GetEffectSource(root->InstanceId, address, in listener);
            if (actor != 0)
            {
                var key = (actor, GetEffectFile(resource));
                counts[key] = counts.GetValueOrDefault(key) + blocks;
            }
        }

        var localPlayer = _dalamudUtil.GetPlayerPtr();
        var largest = counts.GroupBy(entry => entry.Key.Actor)
            .Select(group => new
            {
                IsLocal = group.Key == localPlayer,
                Pair = _pairManager.GetPairByPtr(group.Key),
                Blocks = group.Sum(entry => entry.Value),
                Effect = group.MaxBy(entry => entry.Value)
            })
            .Where(item => item.IsLocal ? Path.IsPathFullyQualified(item.Effect.Key.File) && item.Effect.Key.File.EndsWith(".avfx", StringComparison.Ordinal) : item.Pair is { IsPaired: true })
            .MaxBy(item => item.Blocks);

        if (largest == null)
        {
            _lastLocalEffect = null;

            return;
        }

        var file = largest.Effect.Key.File;
        string message;
        if (largest.IsLocal)
        {
            // We cannot cycle ourselves, so avoid repeating the same local warning every ten seconds
            if (string.Equals(file, _lastLocalEffect, StringComparison.Ordinal))
            {
                return;
            }

            _lastLocalEffect = file;
            Logger.LogWarning("VFX pool {used}/{capacity}, local player with {blocks} blocks, {effectBlocks} from {file}",
                capacity - free, capacity, largest.Blocks, largest.Effect.Value, file);

            var effect = Path.GetFileName(file);
            var modRoot = _penumbra.ModDirectory?.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
            if (!string.IsNullOrEmpty(modRoot) && file.StartsWith(modRoot + "/", StringComparison.OrdinalIgnoreCase) && file[(modRoot.Length + 1)..].Split('/', 2) is [var directory, _])
            {
                var modName = _penumbra.GetMods().FirstOrDefault(mod => string.Equals(mod.Key, directory, StringComparison.OrdinalIgnoreCase)).Value;
                if (!string.IsNullOrWhiteSpace(modName))
                {
                    effect = $"{effect} from {modName}";
                }
            }

            message = $"VFX pool at {(capacity - free) / (double)capacity:P1}. Your modded effect {effect} may be responsible. Check /xllog for details.";
            Mediator.Publish(new EventMessage(new Event(nameof(VfxPoolGuard), EventSeverity.Error, message)));
        }
        else
        {
            _lastLocalEffect = null;
            if (largest.Pair is not { } pair || !pair.CanCycleForVfx(file))
            {
                return;
            }

            Logger.LogWarning("VFX pool {used}/{capacity}, cycling {uid} with {blocks} blocks, {effectBlocks} from {file}",
                capacity - free, capacity, pair.UserData.UID, largest.Blocks, largest.Effect.Value, file);
            Mediator.Publish(new CyclePauseMessage(pair.UserData));
            message = $"VFX pool at {(capacity - free) / (double)capacity:P1}. Cycling pause for {pair.PlayerName} ({pair.UserData.UID}). Check /xllog for details.";
            Mediator.Publish(new EventMessage(new Event(pair.PlayerName, pair.UserData, nameof(VfxPoolGuard), EventSeverity.Error, message)));
        }

        Mediator.Publish(new NotificationMessage("VFX pool usage", message, NotificationType.Error));
    }

    // This nonsense is why we can't have nice things
    private Dictionary<nint, int> CountBlocks(nint pool, int capacity)
    {
        var counts = new Dictionary<nint, int>();
        nint end = pool + (nint)capacity * BlockSize;
        for (var block = (ApricotBlock*)pool; (nint)block < end; block++)
        {
            // Free slots contain a free list index. Live Apricot instances share virtual method 13
            nint table = block->VTable;
            nint type = table - _instanceTable;
            if (type is < -0x120 or > 0x3BD8 || ((nint*)table)[SharedMethodIndex] != ((nint*)_instanceTable)[SharedMethodIndex])
            {
                continue;
            }

            // Every emitter and particle points to its owning AVFX instance in the same pool
            nint instance = block->Instance;
            if (instance < pool || instance >= end || (instance - pool) % BlockSize != 0 || ((ApricotBlock*)instance)->VTable != _instanceTable)
            {
                continue;
            }

            // Game build 2026.11.25. Each vtable offset identifies where the instance stores its extra pool allocation
            nint* buffers = type switch
            {
                0 => &block->InstanceBuffer,
                0x17B8 => &block->LightBuffer,
                0x2890 or 0x2C98 or 0x2DF0 or 0x34A8 or 0x3A80 => &block->Buffer3F8,
                0x30A0 => &block->Buffer400,
                0x29E8 or 0x3918 => &block->Buffer410,
                0x2F48 => &block->Buffer418,
                0x37B8 => &block->Buffer420,
                0x31F8 => &block->FirstBuffer,
                _ => null,
            };

            int blocks = 1;
            if (buffers != null)
            {
                // The particle with its buffer at 0x430 can also allocate up to three more
                int count = buffers == &block->FirstBuffer ? 1 + Math.Clamp(block->ExtraBufferCount, 0, 3) : 1;
                for (int i = 0; i < count; i++)
                {
                    var buffer = buffers[i];
                    // The light points 0x130 bytes into its allocation
                    if (buffers == &block->LightBuffer)
                    {
                        buffer -= ApricotBlock.LightOffset;
                    }

                    if (buffer >= pool && buffer < end && (buffer - pool) % BlockSize == 0)
                    {
                        blocks++;
                    }
                }
            }

            counts[instance] = counts.GetValueOrDefault(instance) + blocks;
        }

        return counts;
    }

    private (nint Actor, nint Resource) GetEffectSource(int instanceId, nint address, in ApricotListener listener)
    {
        if (listener.VTable == _gearListener)
        {
            // Equipment slots share one CharacterBase listener. The upper 32 bits of each effect handle identify its instance
            var model = listener.DrawObject;
            var actor = _penumbra.GetActorFromDrawObject(model);
            var slots = Read<nint>(model + SlotsOffset);
            int count = Read<int>(model + SlotCountOffset);
            for (int i = 0; i < count && i < 64; i++)
            {
                var resource = Read<nint>(slots + i * sizeof(nint));
                if (resource != 0 && Read<int>(resource + GearInstanceIdOffset) == instanceId)
                {
                    return (actor, resource);
                }
            }

            return (actor, 0);
        }

        if (listener.VTable != _actorListener && listener.VTable != _sceneListener)
        {
            return default;
        }

        // The caster can be an object table index or a draw object
        int index = listener.CasterIndex;
        var caster = listener.CasterType == 0 && index is >= 0 and < 200 ? _dalamudUtil.GetCharacterFromObjectTableByIndex(index)?.Address ?? 0 : 0;
        if (caster == 0)
        {
            caster = _penumbra.GetActorFromDrawObject(listener.DrawObject);
        }

        // VfxData starts with its listener. VfxObject embeds it immediately after DrawObject
        return (caster, Read<nint>(address + (listener.VTable == _actorListener ? ActorResourceOffset : SceneResourceOffset)));
    }

    private static string GetEffectFile(nint resource)
    {
        var data = Read<nint>(resource + ResourceObjectOffset);
        var handle = Read<nint>(data + ResourceHandleOffset);
        var name = Read<ApricotResourceHandle>(handle).FileName;
        if (name.Length is 0 or > 1024 || name.Length > name.Capacity)
        {
            return string.Empty;
        }

        byte* bytes = stackalloc byte[(int)name.Length];
        if (ReadProcessMemory(-1, (nint)name.RepresentativePointer, bytes, (nuint)name.Length, 0) == 0)
        {
            return string.Empty;
        }

        var path = new ReadOnlySpan<byte>(bytes, (int)name.Length);

        return Encoding.UTF8.GetString(path[(path.LastIndexOf((byte)'|') + 1)..]).Replace('\\', '/').ToLowerInvariant();
    }

    // Listeners and resources can be released independently of the pool, do not call through a sampled pointer as it could crash the game if it's invalid
    private static T Read<T>(nint address) where T : unmanaged
    {
        T value;

        return address != 0 && ReadProcessMemory(-1, address, &value, (nuint)sizeof(T), 0) != 0 ? value : default;
    }

    // don't remove this, Dalamud's SafeMemory.Read calls the same Windows API at the cost of additional memory allocations
    [LibraryImport("kernel32.dll")]
    private static partial int ReadProcessMemory(nint process, nint address, void* buffer, nuint size, nint bytesRead);

    [StructLayout(LayoutKind.Explicit)]
    private struct ApricotPool
    {
        public const int CapacityOffset = 0xC;

        [FieldOffset(0x00)] public int Free;
        [FieldOffset(0x04)] public nint Blocks;
        [FieldOffset(CapacityOffset)] public int Capacity;
    }

    [StructLayout(LayoutKind.Explicit, Size = BlockSize)]
    private struct ApricotBlock
    {
        public const int LightOffset = 0x130;

        [FieldOffset(0x000)] public nint VTable;
        [FieldOffset(0x1F8)] public nint Instance;
        [FieldOffset(0x228)] public nint InstanceBuffer;
        [FieldOffset(0x230)] public nint LightBuffer;
        [FieldOffset(0x270)] public nint Listener;
        [FieldOffset(0x3F8)] public nint Buffer3F8;
        [FieldOffset(0x400)] public nint Buffer400;
        [FieldOffset(0x410)] public nint Buffer410;
        [FieldOffset(0x418)] public nint Buffer418;
        [FieldOffset(0x420)] public nint Buffer420;
        [FieldOffset(0x428)] public int ExtraBufferCount;
        [FieldOffset(0x430)] public nint FirstBuffer;
        [FieldOffset(0x480)] public int InstanceId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ApricotListener
    {
        [FieldOffset(0x000)] public nint VTable;
        [FieldOffset(0x008)] public nint DrawObject;
        [FieldOffset(0x050)] public int CasterType;
        [FieldOffset(0x058)] public int CasterIndex;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ActorEffect
    {
        [FieldOffset(0x1B8)] public VfxResourceInstance* Resource;
    }

    // ClientStructs does not expose the effect handle on VfxResourceInstance
    [StructLayout(LayoutKind.Explicit)]
    private struct GearEffect
    {
        [FieldOffset(0x64)] public int InstanceId;
    }
}