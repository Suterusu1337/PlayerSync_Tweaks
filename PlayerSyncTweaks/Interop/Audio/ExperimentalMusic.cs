using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using PlayerSyncTweaks.Configuration;
using PlayerSyncTweaks.Interop.Ipc;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks.Interop.Audio;

internal sealed partial class ExperimentalMusic : IDisposable
{
    private sealed class PairPlaybackState(Guid collection, string uid, ushort index, nint actor, ulong objectId, Dictionary<string, string> paths)
    {
        public readonly Guid Collection = collection;
        public readonly string Uid = uid;
        public readonly nint Actor = actor;
        public readonly ushort Index = index;
        public readonly ulong ObjectId = objectId;
        public long PlaybackUntil;
        public bool Filtered;
        public Dictionary<string, string> Paths = paths;
        public volatile HashSet<string>? Effects;
        public Cue? Current;
        public (Cue? Source, ushort Emote, int Slot, ushort Timeline) MutedPerformance;

        public void ClearPlayback()
        {
            Current = null;
            MutedPerformance = default;
            PlaybackUntil = 0;
        }
    }

    private class Cue(PairPlaybackState? pair, nint address, string path)
    {
        public readonly PairPlaybackState? Pair = pair;
        public readonly nint Address = address;
        public readonly string Path = path;
        public bool Playing = true;
        public int Revision;
        public bool Pending;
        public bool Suppressed;
    }

    private delegate nint PlayCue(nint emitter, nint context, float elapsed);
    [Signature("4C 8B DC 56 48 81 EC ?? ?? ?? ?? F3 0F 10 89 54 02 00 00 0F 57 C0 0F 2F C8 48 8B F1 0F 82 ?? ?? ?? ?? 48 8B 81 F8 01 00 00 "
        + "F3 0F 5C CA F3 0F 11 89 54 02 00 00 0F B7 90 A8 04 00 00 66 C1 EA 0D F6 C2 01 0F 84 ?? ?? ?? ?? 49 89 5B 10 49 89 7B 20 4D 89 63 F0 4D 89 6B E8 4D 89 73 E0 E8 ?? ?? ?? ?? "
        + "48 8B 86 F8 01 00 00 48 8B BE 58 02 00 00 48 8B 98 70 02 00 00 48 8B 86 38 02 00 00 44 8B 60 30 4C 8B 68 38", DetourName = nameof(OnPlayCue))]
    private readonly Hook<PlayCue>? _playCue = null;

    private delegate nint DestroyEmitter(nint emitter);
    [Signature("40 53 48 83 EC 20 48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 83 B8 90 2B 00 00 00 74 ?? 48 89 7C 24 30 48 8B BB 00 03 00 00", DetourName = nameof(OnDestroyEmitter))]
    private readonly Hook<DestroyEmitter>? _destroyEmitter = null;

    private unsafe delegate void UpdateTimelineSound(TimelineSound* clip, float elapsed, byte advancing);
    [Signature("48 63 81 C0 00 00 00 48 83 BC C1 A0 00 00 00 00 0F 85 ?? ?? ?? ?? C3", DetourName = nameof(OnUpdateTimelineSound), Fallibility = Fallibility.Fallible)]
    private readonly Hook<UpdateTimelineSound>? _updateTimelineSound = null;

    private unsafe delegate void PlayTimelineSound(TimelineSound* clip);
    [Signature("40 53 55 56 57 48 81 EC ?? ?? ?? ?? 48 8B F9", DetourName = nameof(OnPlayTimelineSound), Fallibility = Fallibility.Fallible)]
    private readonly Hook<PlayTimelineSound>? _playTimelineSound = null;

    private delegate void PrepareEffect(nint instance, byte pass);
    [Signature("88 54 24 10 53 57 48 83 EC 38 B8 00 10 00 00 0F B6 DA 48 8B F9 66 85 81 A8 04 00 00 0F 85 ?? ?? ?? ?? 48 8B 81 28 02 00 00 48 85 C0 0F 84 ?? ?? ?? ?? " +
        "F3 0F 10 05 ?? ?? ?? ?? 0F 2F 40 3C", DetourName = nameof(OnPrepareEffect), Fallibility = Fallibility.Fallible)]
    private readonly Hook<PrepareEffect>? _prepareEffect = null;

    private delegate void DrawEffect(nint instance);
    [Signature("41 56 48 83 EC 30 B8 00 10 00 00 4C 8B F1 66 85 81 A8 04 00 00 75 ?? 48 8B 81 28 02 00 00 48 85 C0 74 ?? F3 0F 10 05 ?? ?? ?? ?? 0F 2F 40 3C", DetourName = nameof(OnDrawEffect), Fallibility = Fallibility.Fallible)]
    private readonly Hook<DrawEffect>? _drawEffect = null;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 48 8D 41 10 B9 03 00 00 00 48 8D", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _actorListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 87 90 00 00 00 48 8D 05 ?? ?? ?? ?? 66 C7 87 4C 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _sceneListener = 0;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PairPlaybackState> _pairs = [];
    private readonly ConcurrentDictionary<nint, PairPlaybackState> _pairsByActor = new();
    private readonly Dictionary<int, PairPlaybackState> _pairsByIndex = [];
    private readonly Dictionary<nint, Cue> _emitters = [];
    private readonly Dictionary<nint, Cue> _localCues = [];
    private bool _initialized;
    private bool _selectionPending;
    private volatile bool _ready;

    private readonly IpcCallerAudio _ipc;
    private readonly IpcManager _playerSync;
    private readonly IFramework _framework;
    private readonly TweaksConfigService _config;
    private readonly IPluginLog _logger;
    private readonly IClientState _clientState;
    private readonly IGameInteropProvider _gameInteropProvider;
    private readonly CancellationTokenSource _stop = new();

    public ExperimentalMusic(IpcManager playerSync, IpcCallerAudio ipc, IFramework framework, TweaksConfigService config, IPluginLog logger, IClientState clientState, IGameInteropProvider interop)
    {
        _ipc = ipc;
        _playerSync = playerSync;
        _playerSync.ResourceAvailabilityChanged += OnConnectionChanged;
        config.Reloaded += OnSettingsChanged;
        _framework = framework;
        _config = config;
        _logger = logger;
        _clientState = clientState;
        _gameInteropProvider = interop;
    }

    public bool Connected => _connected;
    public bool HooksEnabled => _ready;
    public bool RedrawEnabled => _redraw;
    public bool AutoReloadGearEnabled => _ipc.AutoReloadGearEnabled;
    public bool Enabled => _ready && _connected && _redraw && _config.Current.UseExperimentalAudio && !_config.Current.DebugDisableExperimentalAudioHooks;
    private bool AutoPlayLocalSong => Enabled && _config.Current.AutoPlaySongOnTrackSelection && _ipc.AutoReloadGearEnabled && _ipc.APIAvailable;

    public void Dispose()
    {
        _disposed = true;
        _connected = false;
        _playerSync.ResourceAvailabilityChanged -= OnConnectionChanged;
        _config.Reloaded -= OnSettingsChanged;
        _stop.Cancel();
        Stop();
        _ipc.Dispose();
        _stop.Dispose();
        _prepareEffect?.Dispose();
        _drawEffect?.Dispose();
        _playTimelineSound?.Dispose();
        _updateTimelineSound?.Dispose();
        _playCue?.Dispose();
        _destroyEmitter?.Dispose();
    }

    private void Start()
    {
        try
        {
            if (!_initialized)
            {
                _initialized = true;
                _gameInteropProvider.InitializeFromAttributes(this);
            }

            if (_playCue == null || _destroyEmitter == null)
            {
                _logger.Verbose("[MUSIC] AVFX sound routing unavailable");

                return;
            }

            _destroyEmitter.Enable();
            _playCue.Enable();
            _clientState.Login += OnLogin;
            _clientState.TerritoryChanged += OnTerritoryChanged;
            _clientState.Logout += OnLogout;
            _ipc.TrackSelected += OnTrackSelection;
            OnLogin();
            _ready = true;
            _logger.Verbose("[MUSIC] AVFX sound routing ready");
        }
        catch (Exception ex)
        {
            Stop();
            _logger.Warning(ex, "[MUSIC] AVFX sound routing unavailable");

            return;
        }

        UpdateVisualSuppression();
        if (_updateTimelineSound != null && _playTimelineSound != null)
        {
            try
            {
                _updateTimelineSound.Enable();
                _playTimelineSound.Enable();
                _logger.Verbose("[MUSIC] C063 sound routing ready");
            }
            catch (Exception ex)
            {
                _updateTimelineSound.TrySetEnabled(false, _logger);
                _logger.Verbose(ex, "[MUSIC] C063 unavailable, retaining normal redraws for timeline sounds");
            }
        }
    }

    private (HashSet<string>? Swaps, Func<ushort, nint, ulong, bool, bool>? Apply) Prepare(string uid, Guid collection, IEnumerable<string> gamePaths, IReadOnlyDictionary<string, string> mappings,
        HashSet<string>? excluded, HashSet<string>? changed)
    {
        Dictionary<string, string>? paths = null;
        HashSet<string>? effects = null;
        if (excluded != null)
        {
            foreach (var path in excluded)
            {
                paths ??= new(StringComparer.OrdinalIgnoreCase);
                paths[path] = path;
            }
        }

        foreach (var path in gamePaths)
        {
            bool sound = path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);
            if (!sound && !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) || !mappings.TryGetValue(path, out var target) || !Path.IsPathFullyQualified(target))
            {
                continue;
            }

            if (sound)
            {
                paths ??= new(StringComparer.OrdinalIgnoreCase);
                paths[path] = target;
            }
            else
            {
                effects ??= new(StringComparer.OrdinalIgnoreCase);
                effects.Add(target.Replace('\\', '/'));
            }
        }

        if (paths == null && effects == null)
        {
            return default;
        }

        paths ??= new(StringComparer.OrdinalIgnoreCase);
        var swaps = changed is { Count: > 0 } ? GetSongSwaps(collection, changed, mappings) : null;

        return (swaps, (index, actor, objectId, swap) => RegisterPairOnFramework(collection, uid, index, actor, objectId, paths, swap ? swaps : null, effects, excluded != null));
    }

    private unsafe bool RegisterPairOnFramework(Guid collection, string uid, ushort index, nint actor, ulong objectId, Dictionary<string, string> paths,
        HashSet<string>? songSwaps, HashSet<string>? effects, bool filtered)
    {
        lock (_gate)
        {
            if (!_connected || _disposed)
            {
                return songSwaps == null;
            }

            _pairs.TryGetValue(collection, out var pair);
            if (pair != null && (pair.Uid != uid || pair.Actor != actor || pair.Index != index || pair.ObjectId != objectId))
            {
                RemovePairOnFramework(collection);
                pair = null;
            }

            if (pair == null)
            {
                if (_pairsByActor.TryGetValue(actor, out var previous))
                {
                    RemovePairOnFramework(previous.Collection);
                }

                if (_pairsByIndex.TryGetValue(index, out previous))
                {
                    RemovePairOnFramework(previous.Collection);
                }

                pair = new(collection, uid, index, actor, objectId, paths) { Effects = effects, Filtered = filtered };
                _pairs[collection] = pair;
                _pairsByActor[actor] = pair;
                _pairsByIndex[index] = pair;

                return songSwaps == null;
            }

            pair.Filtered = filtered;
            pair.Paths = paths;
            pair.Effects = effects;
            if (pair.Current is { } current && !paths.ContainsKey(current.Path))
            {
                RemoveCue(current, stopPlayback: true);
            }

            if (songSwaps == null)
            {
                return true;
            }

            if (!Enabled || pair.Current is not { } cue || cue is TimelineCue { Live: false } || !songSwaps.Contains(cue.Path) || !paths.ContainsKey(cue.Path) || !_config.Current.IsDjSound(cue.Path))
            {
                return false;
            }

            if (cue is not TimelineCue)
            {
                var clip = ((SoundEmitter*)cue.Address)->Clip;
                if (clip == null ? !cue.Pending : !clip->IsPlaying() && !clip->GetIsLoadingSoundResource())
                {
                    return false;
                }
            }

            ScheduleCuePlayback(cue, paths[cue.Path]);

            return true;
        }
    }

    private void RemovePairOnFramework(Guid collection, bool resumeNativePlayback = false)
    {
        lock (_gate)
        {
            if (!_pairs.Remove(collection, out var pair))
            {
                return;
            }

            _pairsByActor.TryRemove(pair.Actor, out _);
            _pairsByIndex.Remove(pair.Index);
            if (_active.Remove(pair))
            {
                QueuePublish();
            }

            pair.ClearPlayback();
            foreach (var cue in _emitters.Values)
            {
                if (cue.Pair == pair)
                {
                    if (resumeNativePlayback)
                    {
                        ResumeSongPlayback(cue);
                    }

                    RemoveCue(cue, stopPlayback: !resumeNativePlayback);
                }
            }
        }
    }

    private HashSet<string>? GetSongSwaps(Guid collection, HashSet<string> changes, IReadOnlyDictionary<string, string> incomingFileMappings)
    {
        lock (_gate)
        {
            if (!Enabled || !_pairs.TryGetValue(collection, out var pair))
            {
                return null;
            }

            HashSet<string>? swaps = null;
            foreach (var path in changes)
            {
                if (pair.Paths.ContainsKey(path) && incomingFileMappings.ContainsKey(path) && _config.Current.IsDjSound(path))
                {
                    swaps ??= new(StringComparer.OrdinalIgnoreCase);
                    swaps.Add(path);
                }
            }

            if (swaps == null)
            {
                return null;
            }

            var cue = pair.Current;
            if (cue == null || (!cue.Playing && !cue.Pending) || !swaps.Contains(cue.Path) || (cue is TimelineCue timeline && (!timeline.Live || pair.Filtered || _config.Current.MuteSyncDjAudio)))
            {
                _logger.Verbose("[MUSIC] No live song cue, retaining redraw actor: {actor:X} active path: {path}", pair.Actor, cue?.Path ?? string.Empty);

                return null;
            }

            return swaps;
        }
    }

    private void Stop()
    {
        _ipc.TrackSelected -= OnTrackSelection;
        _clientState.Login -= OnLogin;
        _clientState.Logout -= OnLogout;
        _clientState.TerritoryChanged -= OnTerritoryChanged;
        lock (_gate)
        {
            _ready = false;
            _selectionPending = false;

            if (!_ipc.IsUnloading && !_framework.IsFrameworkUnloading && _framework.IsInFrameworkUpdateThread)
            {
                foreach (var cue in _emitters.Values.Concat(_localCues.Values))
                {
                    ResumeSongPlayback(cue);
                }
            }

            foreach (var pair in _active)
            {
                pair.ClearPlayback();
            }

            _localCues.Clear();
            _active.Clear();
            _emitters.Clear();
        }

        _playTimelineSound.TrySetEnabled(false, _logger);
        _updateTimelineSound.TrySetEnabled(false, _logger);
        _prepareEffect.TrySetEnabled(false, _logger);
        _drawEffect.TrySetEnabled(false, _logger);
        _playCue.TrySetEnabled(false, _logger);
        _destroyEmitter.TrySetEnabled(false, _logger);
    }

    private void OnTrackSelection()
    {
        lock (_gate)
        {
            if (_selectionPending || _localCues.Count == 0 || !AutoPlayLocalSong)
            {
                return;
            }

            _selectionPending = true;
            _ = _framework.RunOnTick(RefreshLocalSongs, delayTicks: 1, cancellationToken: _stop.Token);
        }
    }

    private unsafe void RefreshLocalSongs()
    {
        Cue[] cues;
        lock (_gate)
        {
            _selectionPending = false;
            if (!AutoPlayLocalSong || _localCues.Count == 0)
            {
                return;
            }

            cues = [.. _localCues.Values];
        }

        if (_ipc.IsZoning || _ipc.LocalPlayer is not { } player)
        {
            return;
        }

        foreach (var cue in cues)
        {
            try
            {
                var file = _ipc.ResolveGameObjectPath(cue.Path, player.ObjectIndex);
                if (!Path.IsPathFullyQualified(file))
                {
                    continue;
                }

                lock (_gate)
                {
                    if (_localCues.GetValueOrDefault(cue.Address) != cue || !_config.Current.IsDjSound(cue.Path))
                    {
                        continue;
                    }

                    string previous;
                    if (cue is TimelineCue timeline)
                    {
                        if (!timeline.Live)
                        {
                            continue;
                        }

                        previous = timeline.Target ?? timeline.File;
                    }
                    else
                    {
                        var clip = ((SoundEmitter*)cue.Address)->Clip;
                        if (clip == null || !clip->IsPlaying() || clip->SoundResourceHandle == null)
                        {
                            continue;
                        }

                        previous = SoundFile(clip);
                    }

                    if (!Path.IsPathFullyQualified(previous) || string.Equals(Path.GetFullPath(previous), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    _logger.Verbose("[MUSIC] Local selection path: {path} previous: {previous} file: {file}", cue.Path, previous, file);
                    ScheduleCuePlayback(cue, file);
                }
            }
            catch (Exception ex)
            {
                _logger.Verbose(ex, "[MUSIC] Could not check local track path: {path}", cue.Path);
            }
        }
    }

    private unsafe void ScheduleCuePlayback(Cue cue, string? file = null, int delayTicks = 3)
    {
        cue.Pending = true;
        cue.Playing = true;
        if (cue is TimelineCue timeline)
        {
            timeline.Target = file;
            timeline.Verifying = false;
            _logger.Verbose("[MUSIC] C063 queued actor: {actor:X} path: {path} target: {target}", cue.Pair?.Actor ?? 0, cue.Path, file ?? string.Empty);
        }
        else
        {
            ((SoundEmitter*)cue.Address)->PlayTime = -1;
            if (file != null)
            {
                _logger.Verbose("[MUSIC] Swapping AVFX actor: {actor:X} path: {path} target: {target}", cue.Pair?.Actor ?? 0, cue.Path, file);
                StopEmitterClip(cue.Address);
            }
        }

        int revision = ++cue.Revision;
        _ = _framework.RunOnTick(() => ResumeCueOnFramework(cue, revision), delayTicks: delayTicks, cancellationToken: _stop.Token);
    }

    private bool IsCueCurrent(Cue cue, int revision)
    {
        if (!_ready || cue.Revision != revision)
        {
            return false;
        }

        if (cue.Pair == null)
        {
            return _localCues.GetValueOrDefault(cue.Address) == cue;
        }

        return cue == cue.Pair.Current;
    }

    private void ResumeCueOnFramework(Cue cue, int revision)
    {
        lock (_gate)
        {
            if (!IsCueCurrent(cue, revision))
            {
                return;
            }

            if (cue.Pair == null)
            {
                ResumeSongPlayback(cue);
                _logger.Verbose("[MUSIC] Rearmed local sound path: {path}", cue.Path);

                return;
            }
        }

        var pair = cue.Pair;
        bool valid = false;
        try
        {
            var actor = _ipc.Actor(pair.Index);
            valid = actor?.Address == pair.Actor && actor.GameObjectId == pair.ObjectId && _ipc.UsesCollectionOnFramework(pair.Index, pair.Collection);
        }
        catch (Exception ex)
        {
            _logger.Verbose(ex, "[MUSIC] Could not verify actor: {actor:X} path: {path}", pair.Actor, cue.Path);
        }

        lock (_gate)
        {
            if (!IsCueCurrent(cue, revision))
            {
                return;
            }

            if (valid)
            {
                if (Enabled && _config.Current.MuteSyncDjAudio && cue is not TimelineCue)
                {
                    cue.Pending = false;
                    cue.Suppressed = true;
                    cue.Playing = false;
                    RememberPerformance(pair, cue);
                    Track(pair);

                    return;
                }

                ResumeSongPlayback(cue);
            }
            else
            {
                RemovePairOnFramework(pair.Collection, resumeNativePlayback: true);
            }

            _logger.Verbose("[MUSIC] Rearmed sound actor: {actor:X} path: {path} tracking: {tracking}", pair.Actor, cue.Path, valid);
        }
    }
}