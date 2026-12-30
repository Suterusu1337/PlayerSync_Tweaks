using Dalamud.Interface;
using Dalamud.Interface.Colors;
using PlayerSyncTweaks.UI;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks.Interop.Audio;

internal sealed partial class ExperimentalMusic
{
    private readonly HashSet<PairPlaybackState> _active = [];
    private readonly Lock _publishLock = new();
    private volatile HashSet<string> _djs = [];
    private volatile string _manual = string.Empty;
    private volatile bool _connected;
    private volatile bool _disposed;
    private volatile bool _redraw;
    private volatile bool _redrawHooksDisabled;
    private bool _playbackPending;
    private bool _publishPending;
    private Func<ulong, bool>? _priority;
    private volatile Func<string>? _clearLabel;

    public string Manual => _manual;
    public string ClearLabel => _clearLabel?.Invoke() ?? "Clear Sync DJ";

    public void ToggleDj(string uid)
    {
        if (!Enabled)
        {
            return;
        }

        _manual = uid == _manual ? string.Empty : uid;
        QueuePublish();
    }

    public void SetMute(bool muted)
    {
        _config.Current.MuteSyncDjAudio = muted;
        _config.Save();
        QueuePublish();
    }

    public void SetVisuals(bool hidden)
    {
        _config.Current.DisableDjVisualEffects = hidden;
        SaveSettings();
    }

    public void SaveSettings()
    {
        _config.Save();
        OnSettingsChanged();
    }

    private void Disconnect()
    {
        lock (_gate)
        {
            _connected = false;
            _playerSync.PriorityPair = null;
            _priority = null;
            _clearLabel = null;
        }
    }

    private async Task OnConnectionChanged(bool connected)
    {
        if (_connected)
        {
            Disconnect();
            await _framework.RunOnFrameworkThread(() =>
            {
                if (!_disposed)
                {
                    Stop();
                    ResetPairs();
                }
            }).ConfigureAwait(false);
        }

        if (!connected || _disposed || _playerSync.Tweaks is not { } client)
        {
            return;
        }

        _ipc.Refresh();
        _priority = client.SubscribeToChanges(OnPairRemoved, OnRedrawChanged) ? client.RegisterResources(Prepare, collection => RemovePairOnFramework(collection)) : null;
        _connected = _priority != null;
        OnSettingsChanged();
    }

    private void OnRedrawChanged(bool enabled, bool disabled)
    {
        if (_ready && _redraw == enabled && _redrawHooksDisabled == disabled)
        {
            return;
        }

        _redraw = enabled;
        _redrawHooksDisabled = disabled;
        OnSettingsChanged();
    }

    private void OnSettingsChanged()
    {
        if (_disposed || !_connected)
        {
            return;
        }

        _ = _framework.RunOnFrameworkThread(() =>
        {
            if (_disposed || !_connected)
            {
                return;
            }

            if (_redrawHooksDisabled || _config.Current.DebugDisableExperimentalAudioHooks)
            {
                if (_ready)
                {
                    Stop();
                }
            }
            else if (!_ready)
            {
                Start();
            }

            UpdateVisualSuppression();
            lock (_gate)
            {
                if (_active.Count != 0)
                {
                    QueuePlaybackCheck();
                }
            }

            QueuePublish();
        });
    }

    private void ResetPairs()
    {
        lock (_gate)
        {
            foreach (var cue in _emitters.Values)
            {
                ResumeSongPlayback(cue);
            }

            foreach (var pair in _active)
            {
                pair.ClearPlayback();
            }

            _manual = string.Empty;
            _djs = [];
            _active.Clear();
            _pairs.Clear();
            _pairsByActor.Clear();
            _pairsByIndex.Clear();
            _emitters.Clear();
        }
    }

    private void OnPairRemoved(string uid)
    {
        if (_disposed || !_connected)
        {
            return;
        }

        if (uid.Length == 0)
        {
            _ = _framework.RunOnFrameworkThread(() =>
            {
                if (!_disposed)
                {
                    ResetPairs();
                    QueuePublish();
                }
            });

            return;
        }

        if (_manual == uid)
        {
            _manual = string.Empty;
            QueuePublish();
        }
    }

    private void QueuePublish()
    {
        lock (_gate)
        {
            if (_disposed || !_connected || _publishPending)
            {
                return;
            }

            _publishPending = true;
            _ = Task.Run(Publish);
        }
    }

    private void Publish()
    {
        lock (_publishLock)
        {
            HashSet<string> djs = new(StringComparer.Ordinal);
            Func<ulong, bool>? priority;
            string manual;
            bool enabled;
            lock (_gate)
            {
                _publishPending = false;
                if (_disposed || !_connected)
                {
                    return;
                }

                enabled = Enabled;
                manual = _manual;
                if (enabled)
                {
                    foreach (var pair in _active)
                    {
                        if (pair.PlaybackUntil != 0)
                        {
                            djs.Add(pair.Uid);
                        }
                    }

                    if (manual.Length != 0)
                    {
                        djs.Add(manual);
                    }
                }

                _djs = djs;
                priority = _priority;
                _playerSync.PriorityPair = djs.Count == 0 ? null : priority;
            }

            if (_playerSync.Tweaks is not { } client)
            {
                return;
            }

            try
            {
                bool muted = _config.Current.MuteSyncDjAudio;
                bool hidden = _config.Current.DisableDjVisualEffects;
                var users = new string[djs.Count];
                djs.CopyTo(users);
                client.SetPriorityPairs(users, muted ? ".scd" : string.Empty);
                var clearLabel = client.SetPairAction(FontAwesomeIcon.Music, "Set as active DJ", "Clear active DJ", "Clear Sync DJ",
                    "Prioritize this pair as the active DJ. Only bpm*.scd and filenames listed in the Audio Handler are treated as music.", manual, enabled ? ToggleDj : null);
                lock (_gate)
                {
                    if (!_connected || !ReferenceEquals(priority, _priority))
                    {
                        return;
                    }

                    _clearLabel = clearLabel;
                }

                if (enabled)
                {
                    var sound = new PairRowItem(PairRowSlot.SoundActivity, muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeOff, muted ? ImGuiColors.DalamudRed : ImGuiColors.ParsedGreen,
                        muted ? "Click to unmute all sync DJs." : "Click to mute all sync DJs.", _ => SetMute(!_config.Current.MuteSyncDjAudio));
                    var vfx = new PairRowItem(PairRowSlot.VfxActivity, FontAwesomeIcon.WandMagicSparkles, hidden ? ImGuiColors.DalamudRed : ImGuiColors.ParsedGreen,
                        hidden ? "Click to show VFX for all sync DJs." : "Click to hide VFX for all sync DJs.", _ => SetVisuals(!_config.Current.DisableDjVisualEffects));
                    _playerSync.SetPairRowOverride("SyncDJ", 1, true, sound, vfx);
                }

                _playerSync.SetPairRowOverrideUsers("SyncDJ", users);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Could not update Sync DJ controls");
            }
        }
    }
}