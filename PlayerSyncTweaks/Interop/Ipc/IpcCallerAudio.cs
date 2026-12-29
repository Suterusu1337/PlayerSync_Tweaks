using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using PlayerSyncTweaks.Configuration;
using System;

namespace PlayerSyncTweaks.Interop.Ipc;

internal sealed class IpcCallerAudio : IDisposable
{
    private readonly IObjectTable _objects;
    private readonly ICondition _condition;
    private readonly IGameLifecycle _lifecycle;
    private readonly GetCollectionForObject _collection;
    private readonly ResolveGameObjectPath _path;
    private readonly GetGameObjectFromDrawObjectFunc _resolver;
    private readonly Glamourer.Api.IpcSubscribers.AutoReloadGearEnabled _reload;
    private readonly IDisposable _settings;
    private readonly IDisposable _reloadChanged;
    private readonly IDisposable _initialized;
    private readonly IDisposable _disposed;
    private readonly IDisposable _gearInitialized;
    private readonly IDisposable _gearDisposed;
    private volatile Func<nint, nint>? _resolve;
    private volatile bool _autoReload;

    public IpcCallerAudio(IDalamudPluginInterface pi, IObjectTable objects, ICondition condition, IGameLifecycle lifecycle, TweaksConfigService config)
    {
        _objects = objects;
        _condition = condition;
        _lifecycle = lifecycle;
        _collection = new(pi);
        _path = new(pi);
        _resolver = new(pi);
        _reload = new(pi);
        _initialized = Initialized.Subscriber(pi, Refresh);
        _disposed = Disposed.Subscriber(pi, () => _resolve = null);
        _gearInitialized = Glamourer.Api.IpcSubscribers.Initialized.Subscriber(pi, Refresh);
        _gearDisposed = Glamourer.Api.IpcSubscribers.Disposed.Subscriber(pi, () => _autoReload = false);
        _reloadChanged = Glamourer.Api.IpcSubscribers.AutoReloadGearChanged.Subscriber(pi, enabled => _autoReload = enabled);
        _settings = ModSettingChanged.Subscriber(pi, (change, _, _, _) =>
        {
            if (change == ModSettingChange.Setting || change == ModSettingChange.TemporarySetting && config.Current.IncludeTemporaryPenumbraSettings)
            {
                TrackSelected?.Invoke();
            }
        });
    }

    public event Action? TrackSelected;
    public bool APIAvailable => _resolve != null;
    public bool AutoReloadGearEnabled => _autoReload;
    public bool IsUnloading => _lifecycle.GameShuttingDownToken.IsCancellationRequested || _lifecycle.DalamudUnloadingToken.IsCancellationRequested;
    public bool IsZoning => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];
    public IGameObject? LocalPlayer => _objects.LocalPlayer;
    public IGameObject? Actor(int index) => index >= 0 && index < _objects.Length ? _objects[index] : null;
    public nint GetActorFromDrawObject(nint drawObject) => _resolve?.Invoke(drawObject) ?? 0;
    public string ResolveGameObjectPath(string path, ushort index) => _path.Invoke(path, index);

    public bool UsesCollectionOnFramework(ushort index, Guid collection)
    {
        var (valid, _, effective) = _collection.Invoke(index);

        return valid && effective.Id == collection;
    }

    public void Refresh()
    {
        try
        {
            _resolve = _resolver.Invoke();
        }
        catch (Exception)
        {
            _resolve = null;
        }

        try
        {
            _autoReload = _reload.Invoke();
        }
        catch (Exception)
        {
            _autoReload = false;
        }
    }

    public void Dispose()
    {
        _gearInitialized.Dispose();
        _gearDisposed.Dispose();
        _settings.Dispose();
        _reloadChanged.Dispose();
        _initialized.Dispose();
        _disposed.Dispose();
        _resolve = null;
    }
}