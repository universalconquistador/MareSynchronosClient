using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Text;

namespace MareSynchronos.Interop;

public sealed partial class ExperimentalMusic
{
    // C063 plays a sound directly from a PAP timeline, without an AVFX emitter
    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct TimelineSound
    {
        [FieldOffset(0x00)] public nint* VTable;
        [FieldOffset(0x38)] public SchedulerTimeline* Timeline;
        [FieldOffset(0x48)] public byte* Data;
        [FieldOffset(0x84)] public int Type;
        // The scheduler owns four sound handles and selects the current one with Index
        [FieldOffset(0xA0)] public SoundData* FirstSound;
        [FieldOffset(0xC0)] public int Index;
    }

    private sealed class TimelineCue : Cue
    {
        public string File;
        public string? Target;
        public bool Verifying;
        public long LastSeen;
        public bool Live => Environment.TickCount64 - LastSeen < 1000;

        public TimelineCue(PairPlaybackState? pair, nint id, string path, string file) : base(pair, id, path)
        {
            File = file;
        }
    }

    private unsafe void OnUpdateTimelineSound(TimelineSound* clip, float elapsed, byte advancing)
    {
        try
        {
            // C053 shares the update function but has a different data layout
            if (_ready && clip != null && clip->Type == 0x34 && clip->Timeline != null && clip->Data != null && (uint)clip->Index < 4 && clip->VTable[31] == _playTimelineSound)
            {
                var sound = (&clip->FirstSound)[clip->Index];
                // C063 stores the path relative to the start of the cue payload
                int offset = *(int*)(clip->Data + 0x0C);
                if (offset > 0 && (sound != null || _configService.Current.MuteSyncDjAudio) && UpdateTimelineCue(clip, sound, MemoryMarshal.CreateReadOnlySpanFromNullTerminated(clip->Data + offset)))
                {
                    // Slot 31 replaces the sound handles using the original cue's path, sound number and position
                    // Only use the live callback argument here, never a stored scheduler address
                    ((delegate* unmanaged<TimelineSound*, void>)clip->VTable[31])(clip);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not update C063 sound");
        }

        _updateTimelineSound!.OriginalDisposeSafe(clip, elapsed, advancing);
    }

    private unsafe bool UpdateTimelineCue(TimelineSound* clip, SoundData* sound, ReadOnlySpan<byte> gamePath)
    {
        // This runs on every active sound update, so filter ordinary effects without allocating or taking the lock
        Span<char> buffer = stackalloc char[260];
        if (!Encoding.UTF8.TryGetChars(gamePath, buffer, out int length) || !_performanceConfigurationManager.IsDjSound(buffer[..length]))
        {
            return false;
        }

        int index = clip->Timeline->GetOwningGameObjectIndex();
        var path = buffer[..length];
        lock (_gate)
        {
            if (!_ready)
            {
                return false;
            }

            // Object index zero is the local player
            _pairsByIndex.TryGetValue(index, out var pair);
            if (index != 0 && (pair == null || !pair.Paths.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(path)))
            {
                return false;
            }

            // a muted C063 still has a live timeline even when its scd has no native sound handle
            bool playing = sound != null && sound->IsPlaying() && sound->SoundResourceHandle != null;
            if (!playing && (index == 0 || !pair!.Owner.IsDjAudioFiltered))
            {
                return false;
            }

            var current = index == 0 ? _localCues.GetValueOrDefault((nint)clip) : pair!.Current;
            // Leave an existing AVFX cue in control when the same animation also has a timeline sound
            if (current is not null and not TimelineCue || (current is TimelineCue { Live: true } other && other.Address != (nint)clip))
            {
                return false;
            }

            if (current is not TimelineCue { Live: true } cue || cue.Address != (nint)clip || !path.Equals(cue.Path, StringComparison.OrdinalIgnoreCase))
            {
                cue = new TimelineCue(pair, (nint)clip, path.ToString(), playing ? TimelineFile(sound) : string.Empty);
                if (pair != null)
                {
                    pair.Current = cue;
                }
                else
                {
                    _localCues[cue.Address] = cue;
                }

                _logger.LogTrace("[MUSIC] C063 captured index: {index} actor: {actor:X} path: {path} file: {file} sound: {sound} enabled: {enabled}",
                    index, pair?.Actor, cue.Path, cue.File, playing ? sound->SoundNumber : 0, Enabled);
            }

            cue.LastSeen = Environment.TickCount64;
            if (!playing || cue.Pending || cue.Target == null)
            {
                return false;
            }

            if (cue.Verifying)
            {
                cue.File = TimelineFile(sound);
                bool matched = string.Equals(cue.File, cue.Target.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
                _logger.LogTrace("[MUSIC] C063 playing index: {index} path: {path} expected: {expected} actual: {actual} matched: {matched} elapsed: {elapsed}",
                    index, cue.Path, cue.Target, cue.File, matched, sound->GetElapsedTime());
                cue.Target = null;
                cue.Verifying = false;

                return false;
            }

            if (pair == null ? !AutoPlayLocalSong : !Enabled)
            {
                cue.Target = null;

                return false;
            }

            cue.Verifying = true;
            _logger.LogTrace("[MUSIC] C063 replay index: {index} path: {path} previous: {previous} target: {target}", index, cue.Path, cue.File, cue.Target);

            return true;
        }
    }

    private static unsafe string TimelineFile(SoundData* sound)
    {
        var file = sound->SoundResourceHandle->FileName.AsSpan();

        return Encoding.UTF8.GetString(file[(file.LastIndexOf((byte)'|') + 1)..]).Replace('/', '\\');
    }
}