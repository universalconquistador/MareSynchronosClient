using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.Interop.GameModel;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.PlayerData.Factories;

// Here lies an attempt to get CO43 and C198 to work without needing to execute the emote twice/record transient resource records
// This works by grabbing the DrawDataContainer.WeaponSlot.System where they attach and digging up the resources with Penumbra's ResolveCollectionPath

public partial class PlayerDataFactory
{
    private sealed class PropCache(Guid collection, uint job)
    {
        public Guid Collection { get; } = collection;
        public uint Job { get; } = job;
        public ConcurrentDictionary<Prop, string[]?> Paths { get; } = new();
        public (ulong Primary, ulong Secondary) Last { get; set; }
    }

    private volatile PropCache? _props;

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _props = null;
    }

    private void ResetProps()
    {
        if (Interlocked.Exchange(ref _props, null) != null)
        {
            Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.Player));
        }
    }

    private void CheckPropCollection()
    {
        if (_props is { } cache && _dalamudUtil.GetPlayerCharacter() is { } player && (cache.Job != _dalamudUtil.ClassJobId 
            || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Penumbra.UsesCollectionOnFramework(player.ObjectIndex, cache.Collection)))
        {
            ResetProps();
        }
    }

    private unsafe void ObserveProps()
    {
        if (!_ipcManager.Penumbra.APIAvailable || _dalamudUtil.IsInGpose || _dalamudUtil.IsInCombat || _dalamudUtil.IsCraftingOrGathering)
        {
            return;
        }

        var player = _dalamudUtil.GetPlayerCharacter();
        if (player == null || player.Address == 0)
        {
            return;
        }

        ref var draw = ref ((Character*)player.Address)->DrawData;
        // Timeline props occupy the system slot or the separate second attachment, never the equipped hand slots
        ref var primary = ref draw.Weapon(DrawDataContainer.WeaponSlot.System);
        ref var secondary = ref draw.UnkWeaponData[0];
        var cache = _props;
        if (cache == null || cache.Job != _dalamudUtil.ClassJobId)
        {
            if ((primary.ModelId.Id == 0 && secondary.ModelId.Id == 0) || _ipcManager.Penumbra.GetCollectionOnFramework(player.ObjectIndex) is not { } collection)
            {
                return;
            }

            _props = cache = new PropCache(collection, _dalamudUtil.ClassJobId);
        }

        var current = (primary.ModelId.Value, secondary.ModelId.Value);
        if (cache.Last == current)
        {
            return;
        }

        cache.Last = current;
        ObserveProp(cache, in primary);
        ObserveProp(cache, in secondary);
    }

    private unsafe void ObserveProp(PropCache cache, in DrawObjectData slot)
    {
        var id = slot.ModelId;
        var prop = new Prop(id.Id, id.Type, id.Variant);
        if (prop.Set == 0 || prop.Body == 0 || !cache.Paths.TryAdd(prop, []))
        {
            return;
        }

        // copy only values, the draw object can disappear before the worker even starts
        var weapon = slot.Weapon;
        byte material = weapon != null && weapon->ModelSetId == prop.Set && weapon->SecondaryId == prop.Body && weapon->Variant == prop.Variant ? weapon->MaterialId : (byte)0;
        if (material == 0)
        {
            // resolve pending props with the same Penumbra metadata we send to pairs
            cache.Paths[prop] = null;
            Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.Player));

            return;
        }

        _ = CaptureProp(cache, prop, material, _dalamudUtil.ApplicationStopping);
    }

    private async Task CaptureProp(PropCache cache, Prop prop, byte material, CancellationToken token, string? manipulations = null)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        _logger.LogInformation("[PROP] Automatically detected temporary prop w{set:D4}b{body:D4} (variant {variant})", prop.Set, prop.Body, prop.Variant);

        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts && ReferenceEquals(cache, _props); attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var paths = prop.ResolvePaths(_dataManager, path => _ipcManager.Penumbra.ResolveCollectionPath(cache.Collection, path), material, manipulations);
                token.ThrowIfCancellationRequested();
                cache.Paths[prop] = paths;
                if (manipulations == null && paths.Length != 0 && ReferenceEquals(cache, _props))
                {
                    Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.Player));
                }

                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (attempt == maxAttempts)
                {
                    cache.Paths.TryRemove(prop, out _);
                    _logger.LogWarning(ex, "Could not capture temporary prop {prop}", prop);

                    return;
                }

                await Task.Delay(250 * attempt, token).ConfigureAwait(false);
            }
        }
    }
}
