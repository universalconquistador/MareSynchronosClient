using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Sound;
using MareSynchronos.Services;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace MareSynchronos.Interop;

// This maps the player's animation's avfx to the sound it started
// This gives us the handle to the playing sound to be able to stop it later

// Credits to Penumbra and Ottermandias for a lot of this code
// https://github.com/xivdev/Penumbra/blob/testing/Penumbra/Interop/Hooks/Animation/ApricotListenerSoundPlay.cs
// https://github.com/xivdev/Penumbra/blob/testing/Penumbra/Interop/VolatileOffsets.cs

public sealed partial class ExperimentalMusic
{
    // The AVFX sound emitter owns the pending cue time and the sound handle its destructor stops
    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct SoundEmitter
    {
        [FieldOffset(0x1F8)] public nint Instance;
        [FieldOffset(0x238)] public SoundDefinition* Definition;
        [FieldOffset(0x254)] public float PlayTime;
        [FieldOffset(0x300)] public SoundData* Clip;
    }

    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct SoundDefinition
    {
        [FieldOffset(0x38)] public byte* Path;
    }

    private void OnLogout(int type, int code) => ClearZoneCues();
    private void OnTerritoryChanged(uint territory) => ClearZoneCues();

    private void ClearZoneCues()
    {
        lock (_gate)
        {
            _localCues.Clear();
            _emitters.Clear();
            foreach (var pair in _pairs.Values)
            {
                pair.ClearPlayback();
            }
        }
    }

    // Removing the scd can end the cue before the performance ends
    private unsafe bool IsDjPlaying(PairPlaybackState pair)
    {
        var cue = pair.Current ?? pair.MutedPerformance.Source;
        if (pair.Current is TimelineCue { Live: false } timeline)
        {
            _logger.LogTrace("[MUSIC] C063 ended actor: {actor:X} path: {path} outstanding target: {target}", pair.Actor, timeline.Path, timeline.Target);
            pair.Current = null;
        }

        if (cue == null || !Enabled || !pair.Owner.IsVisible || !pair.Paths.ContainsKey(cue.Path) || !_performanceConfigurationManager.IsDjSound(cue.Path))
        {
            pair.MutedPerformance = default;

            return false;
        }

        if (pair.Current is { Pending: false, Suppressed: false } and not TimelineCue)
        {
            var clip = ((SoundEmitter*)cue.Address)->Clip;
            cue.Playing = clip != null && (clip->IsPlaying() || clip->GetIsLoadingSoundResource());
        }

        bool playing = pair.Current != null && (cue.Pending || cue.Playing);
        if (!_configService.Current.MuteSyncDjAudio)
        {
            pair.MutedPerformance = default;

            return playing;
        }

        var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(pair.Index);
        if (actor?.Address != pair.Actor || actor.GameObjectId != pair.ObjectId)
        {
            pair.MutedPerformance = default;
            if (cue.Suppressed)
            {
                RemoveCue(cue);
            }

            return false;
        }

        if (pair.MutedPerformance.Source != cue)
        {
            if (!playing && !cue.Suppressed)
            {
                pair.MutedPerformance = default;

                return false;
            }

            RememberPerformance(pair, cue);
        }

        var character = (Character*)actor.Address;
        var performance = pair.MutedPerformance;

        return playing || (performance.Emote != 0 && performance.Emote == character->EmoteController.EmoteId) || (performance.Timeline != 0 && performance.Timeline == character->Timeline.TimelineSequencer.TimelineIds[performance.Slot]);
    }

    // Called on the framework after validating the actor, two emotes can use the same scd
    private static unsafe void RememberPerformance(PairPlaybackState pair, Cue cue)
    {
        var character = (Character*)pair.Actor;
        ushort emote = character->EmoteController.EmoteId;
        pair.MutedPerformance = (cue, emote, 0, 0);
        if (emote != 0 || cue is not TimelineCue timeline)
        {
            return;
        }

        // only the slot that owns this C063 can identify an animation without an emote
        ref var sequencer = ref character->Timeline.TimelineSequencer;
        for (int slot = 0; slot < sequencer.TimelineIds.Length; slot++)
        {
            if ((nint)sequencer.GetSchedulerTimeline((uint)slot) == timeline.Scheduler)
            {
                pair.MutedPerformance = (cue, 0, slot, sequencer.TimelineIds[slot]);

                break;
            }
        }
    }

    // Native playback can start or finish without the AVFX emitter being replaced
    private void UpdateDjPlayback()
    {
        UpdateVisualSuppression();

        lock (_gate)
        {
            foreach (var local in _localCues.Values)
            {
                if (local is TimelineCue { Live: false })
                {
                    _localCues.Remove(local.Address);
                }
            }

            foreach (var pair in _pairs.Values)
            {
                if (pair.MutedPerformance.Source is { } previous && !pair.Owner.HasRecentDjPlayback)
                {
                    pair.MutedPerformance = default;
                    if (previous.Suppressed && pair.Current == previous)
                    {
                        RemoveCue(previous);
                    }
                }

                if (pair.Current != null || pair.Owner.HasRecentDjPlayback)
                {
                    pair.Owner.SetDjPlaying(IsDjPlaying(pair));
                }

                // reapply only when the effective filter changes
                bool mute = ShouldMuteDj(pair.Owner);
                if (pair.Owner.IsDjAudioFiltered != mute && (!mute || pair.Paths.Count != 0) && pair.Owner.CanApplyModdedData)
                {
                    pair.Owner.ReapplyCachedData(doAppearanceChecking: true);
                }
                else if ((!Enabled || !_configService.Current.MuteSyncDjAudio) && !pair.Owner.IsDjAudioFiltered && pair.Current is { Suppressed: true, Pending: false } held and not TimelineCue)
                {
                    // if we unmuted before the sound mappings had been removed
                    ScheduleCuePlayback(held);
                }
            }
        }
    }

    private unsafe nint OnPlayCue(nint address, nint context, float elapsed)
    {
        var emitter = (SoundEmitter*)address;
        try
        {
            // Emitter +0x254 holds the cue timer. A negative value skips playback
            // Emitter +0x1F8 points to the instance. As in Penumbra, only look up the owner when bit 13 (0x2000) is set in the 16 bit flags at instance +0x4A8
            if (emitter != null && emitter->PlayTime >= 0 && _ready && emitter->Instance != 0 && (*(ushort*)(emitter->Instance + 0x4A8) & (1 << 13)) != 0
                && emitter->Definition != null && emitter->Definition->Path != null)
            {
                var path = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(emitter->Definition->Path);
                if (path.Length >= 4 && System.Text.Ascii.EqualsIgnoreCase(path[^4..], ".scd"u8))
                {
                    // Instance +0x270 holds the listener pointer passed to sound playback
                    var listener = *(nint*)(emitter->Instance + 0x270);
                    if (listener != 0)
                    {
                        // Virtual function slot 1 returns the caster when the listener can supply one
                        var caster = (*(delegate* unmanaged<nint, nint>**)listener)[1](listener);
                        if (caster == 0)
                        {
                            // On a VFX listener, the field after the vtable pointer (listener +0x08) is the draw object used to look up the actor
                            caster = _penumbra.GetActorFromDrawObject(((nint*)listener)[1]);
                        }

                        if (caster != 0)
                        {
                            RecordEmitter(caster, emitter, path);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not route AVFX cue");
        }

        return _playCue!.OriginalDisposeSafe(address, context, elapsed);
    }

    private unsafe void RecordEmitter(nint actor, SoundEmitter* emitter, ReadOnlySpan<byte> gamePath)
    {
        // Decode on the stack so ordinary sound effects never allocate a path string
        Span<char> buffer = stackalloc char[260];
        if (!System.Text.Encoding.UTF8.TryGetChars(gamePath, buffer, out int length) || !_performanceConfigurationManager.IsDjSound(buffer[..length]))
        {
            return;
        }

        lock (_gate)
        {
            if (!_ready)
            {
                return;
            }

            if (DalamudUtilService.IsLocalPlayerAddress(actor))
            {
                if (!_localCues.ContainsKey((nint)emitter))
                {
                    _localCues.Add((nint)emitter, new(null, (nint)emitter, buffer[..length].ToString()));
                }

                return;
            }

            if (_emitters.TryGetValue((nint)emitter, out var existing))
            {
                if (existing.Pending || existing.Suppressed)
                {
                    emitter->PlayTime = -1;
                }

                return;
            }

            if (emitter->Clip != null || !_pairsByActor.TryGetValue(actor, out var pair) || !pair.Paths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(buffer[..length], out var path, out var file))
            {
                return;
            }

            var cue = new Cue(pair, (nint)emitter, path);
            _emitters.Add(cue.Address, cue);
            bool enabled = Enabled;
            _logger.LogTrace("[MUSIC] Captured AVFX actor: {actor:X} path: {path} file: {file} enabled: {enabled}", actor, path, file, enabled);
            var previous = pair.Current;
            pair.Current = cue;

            // Keep the live emitter for the next song change even if the game starts this track
            // We need this in case we toggle the feature off/on
            if (!enabled)
            {
                if (previous != null)
                {
                    RemoveCue(previous);
                }

                return;
            }

            if (previous == null)
            {
                ScheduleCuePlayback(cue);

                return;
            }

            // The AVFX callback can run on a worker. Stop on the framework before counting the three ticks
            cue.Pending = true;
            emitter->PlayTime = -1;
            _ = _framework.RunOnTick(() =>
            {
                lock (_gate)
                {
                    RemoveCue(previous, stopPlayback: true);
                    if (pair.Current == cue && cue.Revision == 0)
                    {
                        ScheduleCuePlayback(cue);
                    }
                }
            }, delayTicks: 1, cancellationToken: _dalamudUtil.ApplicationStopping);
        }
    }

    private nint OnDestroyEmitter(nint emitter)
    {
        lock (_gate)
        {
            _localCues.Remove(emitter);
            if (_emitters.TryGetValue(emitter, out var cue))
            {
                RemoveCue(cue);
                _logger.LogTrace("[MUSIC] Emitter ended actor: {actor:X} path: {path}", cue.Pair?.Actor, cue.Path);
            }
        }

        return _destroyEmitter!.OriginalDisposeSafe(emitter);
    }

    private void RemoveCue(Cue cue, bool stopPlayback = false)
    {
        if (cue.Pair?.Current == cue)
        {
            cue.Pair.Current = null;
        }

        if (cue is TimelineCue || _emitters.GetValueOrDefault(cue.Address) != cue)
        {
            return;
        }

        _emitters.Remove(cue.Address);
        if (stopPlayback && Enabled)
        {
            StopEmitterClip(cue.Address);
        }
    }

    private static unsafe void ResumeSongPlayback(Cue cue)
    {
        if (!cue.Pending && !cue.Suppressed)
        {
            return;
        }

        cue.Suppressed = false;
        cue.Pending = false;
        if (cue is TimelineCue)
        {
            return;
        }

        var emitter = (SoundEmitter*)cue.Address;
        if (emitter->Clip == null)
        {
            // Let the existing AVFX resolve the SCD through the actor's current Penumbra collection
            emitter->PlayTime = 0;
        }
    }

    private static unsafe void StopEmitterClip(nint address)
    {
        var emitter = (SoundEmitter*)address;
        var clip = emitter->Clip;
        emitter->Clip = null;
        if (clip != null)
        {
            clip->Stop(0);
        }
    }
}