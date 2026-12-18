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
        public readonly nint Scheduler;
        public string File;
        public string? Target;
        public bool Verifying;
        public long LastSeen;
        public bool Live => Environment.TickCount64 - LastSeen < 1000;

        public unsafe TimelineCue(PairPlaybackState? pair, TimelineSound* clip, string path, string file) : base(pair, (nint)clip, path)
        {
            Scheduler = (nint)clip->Timeline;
            File = file;
        }
    }

    private unsafe void OnPlayTimelineSound(TimelineSound* clip)
    {
        try
        {
            if (Enabled && _configService.Current.MuteSyncDjAudio && UpdateTimelineCue(clip, beforePlay: true))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not check C063 before playback");
        }

        _playTimelineSound!.OriginalDisposeSafe(clip);
    }

    private unsafe void OnUpdateTimelineSound(TimelineSound* clip, float elapsed, byte advancing)
    {
        try
        {
            if (_ready && UpdateTimelineCue(clip, beforePlay: false))
            {
                // replay only through the live scheduler callback, never a stored address
                ((delegate* unmanaged<TimelineSound*, void>)clip->VTable[31])(clip);
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not update C063 sound");
        }

        _updateTimelineSound!.OriginalDisposeSafe(clip, elapsed, advancing);
    }

    private unsafe bool UpdateTimelineCue(TimelineSound* clip, bool beforePlay)
    {
        // C053 shares these functions but has a different data layout
        if (clip == null || clip->Type != 0x34 || clip->Timeline == null || clip->Data == null || clip->VTable[31] != _playTimelineSound!.Address || (!beforePlay && (uint)clip->Index >= 4))
        {
            return false;
        }

        int offset = *(int*)(clip->Data + 0x0C);
        if (offset <= 0)
        {
            return false;
        }

        var gamePath = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(clip->Data + offset);
        // This runs on every active sound update, so filter ordinary effects without allocating or taking the lock
        Span<char> buffer = stackalloc char[260];
        if (!Encoding.UTF8.TryGetChars(gamePath, buffer, out int length) || !_performanceConfigurationManager.IsDjSound(buffer[..length]))
        {
            return false;
        }

        int index = clip->Timeline->GetOwningGameObjectIndex();
        if (beforePlay && index == 0)
        {
            return false;
        }

        var path = buffer[..length];
        lock (_gate)
        {
            if (!_ready)
            {
                return false;
            }

            _pairsByIndex.TryGetValue(index, out var pair);
            if (index != 0 && (pair == null || !pair.Owner.IsVisible || !pair.Paths.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(path)))
            {
                return false;
            }

            var current = index == 0 ? _localCues.GetValueOrDefault((nint)clip) : pair!.Current;
            // A new play starts a new performance, ordinary updates must not replace a different live cue
            if (!beforePlay && (current is not null and not TimelineCue || current is TimelineCue { Live: true } other && other.Address != (nint)clip))
            {
                return false;
            }

            var sound = beforePlay ? null : (&clip->FirstSound)[clip->Index];
            bool playing = sound != null && sound->IsPlaying() && sound->SoundResourceHandle != null;
            if (!beforePlay && !playing && (pair == null || !pair.Owner.IsDjAudioFiltered && current is not TimelineCue { Suppressed: true }))
            {
                return false;
            }

            if (beforePlay || current is not TimelineCue { Live: true } cue || cue.Address != (nint)clip || !path.Equals(cue.Path, StringComparison.OrdinalIgnoreCase))
            {
                cue = new TimelineCue(pair, clip, path.ToString(), playing ? TimelineFile(sound) : string.Empty) { Suppressed = beforePlay };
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
            if (beforePlay)
            {
                return true;
            }

            // we could unmute before the first filtered update reaches Penumbra
            if (cue.Suppressed && (!Enabled || !_configService.Current.MuteSyncDjAudio) && !pair!.Owner.IsDjAudioFiltered)
            {
                cue.Suppressed = false;

                return !playing;
            }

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