using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using PlayerSyncTweaks.Configuration;
using PlayerSyncTweaks.UI;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks.Interop.Ipc;

internal sealed class IpcManager : IDisposable
{
    private const string PlayerSync = "MareSempiterne";
    private const int RefreshPending = 1;
    private const int UnloadPending = 2;
    private const int RefreshRunning = 4;
    private const int StartupPending = 8;
    private static readonly Version MinimumVersion = new(1, 15, 7, 1);
    internal static readonly string Requirement = $"Enable PlayerSync {MinimumVersion} or later to use PlayerSync Tweaks.";
    private readonly IDalamudPluginInterface _pi;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _interop;
    private readonly TweaksConfigService _config;
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<object> _ready;
    private readonly INotificationManager _notifications;
    private readonly IChatGui _chat;
    private readonly ITweaksIpcConsumer _client;
    private DisplayCullingManager? _display;
    private volatile bool _pairRowsAvailable;
    private volatile bool _playerSyncActive;
    private int _pending;
    private volatile bool _disposed;
    private volatile ITweaksIpc? _tweaks;

    internal event Action? PlayerSyncChanged;
    internal event Action? PairRowsReady;
    internal event Func<bool, Task>? ResourceAvailabilityChanged;
    internal Func<ulong, bool>? PriorityPair { get; set; }
    private bool _resourcesAvailable;
    internal ITweaksIpc? Tweaks => _tweaks;
    internal bool PlayerSyncActive => _playerSyncActive;
    internal bool Connected => _display != null;
    internal bool DisplayAvailable => _display?.Available == true;
    internal string Status { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); } = Requirement;

    internal IpcManager(IDalamudPluginInterface pi, IFramework framework, IGameInteropProvider interop, TweaksConfigService config, IPluginLog log, INotificationManager notifications, IChatGui chat)
    {
        _pi = pi;
        _framework = framework;
        _interop = interop;
        _config = config;
        _log = log;
        _notifications = notifications;
        _chat = chat;
        _client = TweaksIpc.CreateIpcClient(pi);
        _ready = pi.GetIpcSubscriber<object>("PlayerSync.Tweaks.Ready");
    }

    internal void Start()
    {
        _ready.Subscribe(OnReady);
        _pi.ActivePluginsChanged += OnActivePluginsChanged;
        QueueRefresh(StartupPending);
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Contains(PlayerSync))
        {
            QueueRefresh(args.Kind == PluginListInvalidationKind.Unloaded ? UnloadPending : RefreshPending);
        }
        else if (args.AffectedInternalNames.Contains(_pi.InternalName))
        {
            Refresh();
        }
    }

    private void OnReady() => QueueRefresh(UnloadPending);

    internal void Refresh() => QueueRefresh(RefreshPending);

    private void QueueRefresh(int change)
    {
        if (!_disposed && Interlocked.Or(ref _pending, change) == 0)
        {
            ScheduleRefresh();
        }
    }

    private void ScheduleRefresh() => _ = _framework.RunOnTick(() => Task.Run(RefreshAsync), delayTicks: 1);

    private async Task RefreshAsync()
    {
        int changes = Interlocked.Exchange(ref _pending, RefreshRunning);
        try
        {
            if (_disposed)
            {
                return;
            }

            var host = _pi.InstalledPlugins.FirstOrDefault(plugin => plugin.IsLoaded && string.Equals(plugin.InternalName, PlayerSync, StringComparison.Ordinal));
            bool compatible = host?.Version >= MinimumVersion;
            bool hasPairLookup = compatible && _pi.GetIpcSubscriber<object>($"PlayerSync.Tweaks.{nameof(ITweaksIpc.GetPairUid)}").HasFunction;
            bool rows = hasPairLookup && _pi.GetIpcSubscriber<object>($"PlayerSync.Tweaks.{nameof(ITweaksIpc.SetPairRowOverride)}").HasFunction;
            bool reload = (changes & UnloadPending) != 0;
            bool ready = rows && (!_pairRowsAvailable || reload);
            if (_disposed)
            {
                return;
            }

            _tweaks = hasPairLookup ? _client : null;
            if (_playerSyncActive != compatible)
            {
                _playerSyncActive = compatible;
                PlayerSyncChanged?.Invoke();
            }

            _pairRowsAvailable = rows;
            if (ready)
            {
                PairRowsReady?.Invoke();
            }

            bool resources = rows && _pi.GetIpcSubscriber<object>($"PlayerSync.Tweaks.{nameof(ITweaksIpc.RegisterResources)}").HasFunction;
            if (ResourceAvailabilityChanged is { } update && (resources != _resourcesAvailable || resources && reload))
            {
                _resourcesAvailable = resources;
                try
                {
                    await update(resources).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _resourcesAvailable = false;
                    _log.Warning(ex, "Could not connect to PlayerSync resource handling");
                }
            }

            bool notify = !compatible && (changes & StartupPending) != 0 && (_pi.Reason & PluginLoadReason.Boot) == 0;
            bool reconnect = compatible ? reload || !Connected : Connected;
            var direct = reconnect && compatible ? ConnectDisplay() : null;
            if (!notify && (!reconnect || !Connected && direct == null))
            {
                return;
            }

            await _framework.RunOnFrameworkThread(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (notify)
                {
                    _chat.Print($"PlayerSyncTweaks is not running as it requires a minimum version of at least {MinimumVersion} of PlayerSync to be active.");
                }

                Disconnect();
                if (direct != null)
                {
                    _display = new(_framework, _interop, _config, _log, direct, this);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not refresh PlayerSync integration");
        }
        finally
        {
            if (Interlocked.And(ref _pending, ~RefreshRunning) != RefreshRunning && !_disposed)
            {
                ScheduleRefresh();
            }
        }
    }

    private Func<ulong, bool>? ConnectDisplay()
    {
        try
        {
            var connect = _pi.GetIpcSubscriber<Func<ulong, bool>?>("PlayerSync.Tweaks.DisplayPriority");
            if (!connect.HasFunction)
            {
                Status = "Update PlayerSync to use Display Priority.";

                return null;
            }

            var direct = connect.InvokeFunc();
            Status = direct == null ? "Waiting for PlayerSync to finish loading." : string.Empty;

            return direct;
        }
        catch (Exception ex)
        {
            Status = "Could not connect to PlayerSync. Try again after it finishes loading.";
            _log.Warning(ex, "Could not connect to PlayerSync");

            return null;
        }
    }

    internal bool SetPairRowOverride(string id, int sortPriority, bool rgbName, params PairRowItem[] items)
    {
        return UpdatePairRows(client =>
        {
            var controls = Array.ConvertAll(items, item => ((int)item.Slot, item.Icon, item.Color, item.Tooltip, item.OnClick != null));

            return client.SetPairRowOverride(id, sortPriority, rgbName, controls, (index, uid) => items[index].OnClick?.Invoke(uid));
        });
    }

    internal bool SetPairRowOverrideUsers(string id, params string[] uids) => UpdatePairRows(client => client.SetPairRowOverrideUsers(id, uids));

    private bool UpdatePairRows(Func<ITweaksIpc, bool> update)
    {
        if (_disposed || !_pairRowsAvailable)
        {
            return false;
        }

        try
        {
            return update(_client);
        }
        catch (IpcNotReadyError)
        {
            return false;
        }
    }

    internal void SendNotification(string title, string message, NotificationType severity, string source, string? uid)
    {
        if (_disposed)
        {
            return;
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            _ = Task.Run(() => SendNotification(title, message, severity, source, uid));

            return;
        }

        try
        {
            if (Tweaks?.SendNotification(title, message, severity, source, uid ?? string.Empty) == true)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not send notification to PlayerSync");
        }

        _notifications.AddNotification(new Notification { Title = title, Content = message, Type = severity });
    }

    private void Disconnect()
    {
        _display?.Dispose();
        _display = null;
    }

    public void Dispose()
    {
        _disposed = true;
        _pairRowsAvailable = false;
        PlayerSyncChanged = null;
        PairRowsReady = null;
        ResourceAvailabilityChanged = null;
        PriorityPair = null;
        _ready.Unsubscribe(OnReady);
        _tweaks = null;
        _client.Dispose();
        _pi.ActivePluginsChanged -= OnActivePluginsChanged;
        Disconnect();
    }
}