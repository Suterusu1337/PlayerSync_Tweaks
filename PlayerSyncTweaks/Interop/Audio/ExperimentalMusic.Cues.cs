using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Sound;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PlayerSyncTweaks.Interop.Audio;

internal sealed partial class ExperimentalMusic
{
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

    private volatile nint _localActor;

    private void OnLogin() => _localActor = _ipc.LocalPlayer?.Address ?? 0;

    private void OnLogout(int type, int code)
    {
        _localActor = 0;
        ClearZoneCues();
    }

    private void OnTerritoryChanged(uint territory) => ClearZoneCues();

    private void ClearZoneCues()
    {
        lock (_gate)
        {
            _localCues.Clear();
            _emitters.Clear();
            foreach (var pair in _active)
            {
                pair.ClearPlayback();
            }

            _active.Clear();
            QueuePublish();
        }
    }

    private unsafe bool IsDjPlaying(PairPlaybackState pair)
    {
        var cue = pair.Current ?? pair.MutedPerformance.Source;
        if (pair.Current is TimelineCue { Live: false } timeline)
        {
            _logger.Verbose("[MUSIC] C063 ended actor: {actor:X} path: {path} outstanding target: {target}", pair.Actor, timeline.Path, timeline.Target ?? string.Empty);
            pair.Current = null;
        }

        if (cue == null || !Enabled || !pair.Paths.ContainsKey(cue.Path) || !_config.Current.IsDjSound(cue.Path))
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
        if (!_config.Current.MuteSyncDjAudio)
        {
            pair.MutedPerformance = default;

            return playing;
        }

        var actor = _ipc.Actor(pair.Index);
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

    private static unsafe void RememberPerformance(PairPlaybackState pair, Cue cue)
    {
        var character = (Character*)pair.Actor;
        ushort emote = character->EmoteController.EmoteId;
        pair.MutedPerformance = (cue, emote, 0, 0);
        if (emote != 0 || cue is not TimelineCue timeline)
        {
            return;
        }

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

    private void Track(PairPlaybackState pair)
    {
        _active.Add(pair);
        QueuePlaybackCheck();
    }

    private void QueuePlaybackCheck(int delay = 0)
    {
        if (!_playbackPending && _ready)
        {
            _playbackPending = true;
            _ = _framework.RunOnTick(UpdateDjPlayback, delay: TimeSpan.FromMilliseconds(delay), delayTicks: 1, cancellationToken: _stop.Token);
        }
    }

    private void UpdateDjPlayback()
    {
        lock (_gate)
        {
            _playbackPending = false;
            if (!_ready)
            {
                return;
            }

            bool localTimeline = false;
            foreach (var local in _localCues.Values)
            {
                if (local is TimelineCue { Live: false })
                {
                    _localCues.Remove(local.Address);
                }
                else if (local is TimelineCue)
                {
                    localTimeline = true;
                }
            }

            long now = Environment.TickCount64;
            foreach (var pair in _active)
            {
                bool wasPlaying = pair.PlaybackUntil != 0;
                if ((!Enabled || !_config.Current.MuteSyncDjAudio) && !pair.Filtered && pair.Current is { Suppressed: true, Pending: false } held and not TimelineCue)
                {
                    ScheduleCuePlayback(held);
                }

                if (IsDjPlaying(pair))
                {
                    pair.PlaybackUntil = long.MaxValue;
                }
                else if (pair.PlaybackUntil == long.MaxValue)
                {
                    pair.PlaybackUntil = now + 5000;
                }
                else if (pair.PlaybackUntil <= now)
                {
                    pair.PlaybackUntil = 0;
                    pair.MutedPerformance = default;
                    if (pair.Current is { Suppressed: true } or { Playing: false, Pending: false })
                    {
                        RemoveCue(pair.Current);
                    }
                }

                if (wasPlaying != (pair.PlaybackUntil != 0))
                {
                    QueuePublish();
                }
            }

            _active.RemoveWhere(pair => pair.PlaybackUntil == 0 && pair.Current == null);
            if (Enabled && _active.Count > 0 || localTimeline)
            {
                QueuePlaybackCheck(500);
            }
        }
    }

    private unsafe nint OnPlayCue(nint address, nint context, float elapsed)
    {
        var emitter = (SoundEmitter*)address;
        try
        {
            if (emitter != null && emitter->PlayTime >= 0 && _ready && emitter->Instance != 0 && (*(ushort*)(emitter->Instance + 0x4A8) & (1 << 13)) != 0
                && emitter->Definition != null && emitter->Definition->Path != null)
            {
                var path = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(emitter->Definition->Path);
                if (path.Length >= 4 && System.Text.Ascii.EqualsIgnoreCase(path[^4..], ".scd"u8))
                {
                    var listener = *(nint*)(emitter->Instance + 0x270);
                    if (listener != 0)
                    {
                        var caster = (*(delegate* unmanaged<nint, nint>**)listener)[1](listener);
                        RecordEmitter(caster, address, path, caster == 0 ? ((nint*)listener)[1] : 0);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Verbose(ex, "[MUSIC] Could not route AVFX cue");
        }

        return _playCue!.OriginalDisposeSafe(address, context, elapsed);
    }

    private unsafe void RecordEmitter(nint actor, nint address, ReadOnlySpan<byte> gamePath, nint drawObject)
    {
        Span<char> buffer = stackalloc char[260];
        if (!System.Text.Encoding.UTF8.TryGetChars(gamePath, buffer, out int length) || !_config.Current.IsDjSound(buffer[..length]))
        {
            return;
        }

        if (actor == 0 && drawObject != 0)
        {
            if (!_framework.IsInFrameworkUpdateThread)
            {
                QueueDrawEmitter(drawObject, address, buffer[..length]);

                return;
            }

            actor = _ipc.GetActorFromDrawObject(drawObject);
        }

        CaptureEmitter(actor, address, buffer[..length]);
    }

    private unsafe void QueueDrawEmitter(nint drawObject, nint address, ReadOnlySpan<char> path)
    {
        lock (_gate)
        {
            var emitter = (SoundEmitter*)address;
            if (!_ready || !_ipc.APIAvailable || _framework.IsFrameworkUnloading || emitter->Clip != null || _emitters.ContainsKey(address) || _localCues.ContainsKey(address))
            {
                return;
            }

            // hold the sound until penumbra can resolve its owner on the framework thread
            var pending = new Cue(null, address, path.ToString()) { Pending = true };
            float playTime = emitter->PlayTime;
            _ = _framework.RunOnTick(() => ResolveDrawEmitter(drawObject, pending, playTime), delayTicks: 1, cancellationToken: _stop.Token);
            _emitters.Add(address, pending);
            emitter->PlayTime = -1;
        }
    }

    private unsafe void ResolveDrawEmitter(nint drawObject, Cue pending, float playTime)
    {
        lock (_gate)
        {
            // the sound may have ended and its address may have been reused
            if (!_ready || _emitters.GetValueOrDefault(pending.Address) != pending)
            {
                return;
            }

            _emitters.Remove(pending.Address);
            ((SoundEmitter*)pending.Address)->PlayTime = playTime;
            try
            {
                CaptureEmitter(_ipc.GetActorFromDrawObject(drawObject), pending.Address, pending.Path, deferred: true);
            }
            catch (Exception ex)
            {
                _logger.Verbose(ex, "[MUSIC] Could not resolve sound owner");
            }
        }
    }

    private unsafe void CaptureEmitter(nint actor, nint address, ReadOnlySpan<char> gamePath, bool deferred = false)
    {
        lock (_gate)
        {
            if (!_ready || actor == 0)
            {
                return;
            }

            // the audio callback can run off the framework thread
            if (!_pairsByActor.TryGetValue(actor, out var pair))
            {
                if (actor == _localActor && !_localCues.ContainsKey(address))
                {
                    _localCues.Add(address, new(null, address, gamePath.ToString()));
                }

                return;
            }

            var emitter = (SoundEmitter*)address;
            if (_emitters.TryGetValue(address, out var existing))
            {
                if (existing.Pending || existing.Suppressed)
                {
                    emitter->PlayTime = -1;
                }

                return;
            }

            if (!pair.Paths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(gamePath, out var path, out var file))
            {
                return;
            }

            var cue = new Cue(pair, address, path);
            _emitters.Add(cue.Address, cue);
            bool enabled = Enabled;
            _logger.Verbose("[MUSIC] Captured AVFX actor: {actor:X} path: {path} file: {file} enabled: {enabled}", actor, path, file, enabled);
            var previous = pair.Current;
            pair.Current = cue;
            Track(pair);

            if (!enabled || emitter->Clip != null)
            {
                if (previous != null)
                {
                    RemoveCue(previous);
                }

                return;
            }

            if (previous == null || deferred)
            {
                if (previous != null)
                {
                    RemoveCue(previous, stopPlayback: true);
                }

                ScheduleCuePlayback(cue, delayTicks: deferred && previous == null ? 2 : 3);

                return;
            }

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
            }, delayTicks: 1, cancellationToken: _stop.Token);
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
                _logger.Verbose("[MUSIC] Emitter ended actor: {actor:X} path: {path}", cue.Pair?.Actor ?? 0, cue.Path);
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