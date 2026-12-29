using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using PlayerSyncTweaks.Configuration;
using PlayerSyncTweaks.Interop.Audio;
using PlayerSyncTweaks.Interop.Ipc;
using PlayerSyncTweaks.Interop.Mitigations;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks;

public sealed partial class Plugin : IAsyncDalamudPlugin
{
    private readonly IDalamudPluginInterface _pi;
    private readonly ICommandManager _commands;
    private readonly IFramework _framework;
    private readonly IpcManager _ipc;
    private readonly ShaderBufferGuard _shader;
    private readonly VfxPoolGuard _vfx;
    private readonly ExperimentalMusic _music;
    private readonly SettingsUi _settings;
    private readonly TweaksConfigService _config;
    private readonly WindowSystem _windows = new("PlayerSyncTweaks");
    private volatile bool _disposed;
    private bool _ownsPst;
    private bool _ownsTweaks;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework, IGameInteropProvider interop, IPluginLog log,
        ISigScanner scanner, IObjectTable objects, ICondition condition, INotificationManager notifications, IClientState clientState, IGameLifecycle lifecycle)
    {
        _pi = pi;
        _commands = commands;
        _framework = framework;
        _config = new(pi, log);
        _ipc = new(pi, framework, interop, _config, log, notifications);
        _shader = new(log, interop, scanner);
        _vfx = new(log, interop, framework, objects, condition, _ipc, new IpcCallerPenumbra(pi, log));
        _music = new(_ipc, new IpcCallerAudio(pi, objects, condition, lifecycle, _config), framework, _config, log, clientState, interop);
        _ipc.GuardsAvailableChanged += UpdateGuards;
        _config.GuardsChanged += OnGuardsChanged;
        _settings = new(_ipc, _config, pi, _shader, _vfx, _music);
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await _config.StartAsync(cancellationToken).ConfigureAwait(false);
        _ipc.Start();
        _windows.AddWindow(_settings);
        var command = new CommandInfo((_, _) => Toggle()) { HelpMessage = "Open PlayerSync Tweaks settings" };
        _ownsPst = _commands.AddHandler("/pst", command);
        _ownsTweaks = _commands.AddHandler("/ptweaks", command);
        _pi.UiBuilder.OpenConfigUi += OpenSettings;
        _pi.UiBuilder.OpenMainUi += Toggle;
        _pi.UiBuilder.Draw += _windows.Draw;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _config.GuardsChanged -= OnGuardsChanged;
        _ipc.GuardsAvailableChanged -= UpdateGuards;
        _pi.UiBuilder.Draw -= _windows.Draw;
        _pi.UiBuilder.OpenConfigUi -= OpenSettings;
        _pi.UiBuilder.OpenMainUi -= Toggle;
        if (_ownsPst)
        {
            _commands.RemoveHandler("/pst");
        }

        if (_ownsTweaks)
        {
            _commands.RemoveHandler("/ptweaks");
        }

        await _framework.RunOnFrameworkThread(() =>
        {
            _music.Dispose();
            _vfx.Dispose();
            _shader.Dispose();
            _ipc.Dispose();
            _windows.RemoveAllWindows();
            _settings.Dispose();
        }).ConfigureAwait(false);
        await _config.DisposeAsync().ConfigureAwait(false);
    }

    private void UpdateGuards(bool available)
    {
        var settings = _config.Current;
        _shader.TrySetEnabled(available && settings.EnableShaderBufferGuard);
        _vfx.TrySetEnabled(available && settings.EnableVfxPoolGuard);
    }

    private void OnGuardsChanged()
    {
        _ = _framework.RunOnFrameworkThread(() =>
        {
            if (!_disposed && _ipc.GuardsAvailable)
            {
                UpdateGuards(true);
            }
        });
    }

    private void OpenSettings() => ShowSettings(false);

    private void Toggle() => ShowSettings(true);

    private void ShowSettings(bool toggle)
    {
        _ = _framework.RunOnFrameworkThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (toggle)
            {
                _settings.Toggle();
            }
            else
            {
                _settings.IsOpen = true;
                _settings.Collapsed = false;
                _settings.BringToFront();
            }
        });
    }
}
