using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Penumbra.Api.IpcSubscribers;
using Penumbra.Api.Wrappers;
using System;
using System.Linq;

namespace PlayerSyncTweaks.Interop.Ipc;

internal sealed class IpcCallerPenumbra(IDalamudPluginInterface pi, IPluginLog log)
{
    private readonly ICallGateSubscriber<bool> _enabled = pi.GetIpcSubscriber<bool>(GetEnabledState.Label);
    private readonly GetGameObjectFromDrawObjectFunc _getActor = new(pi);
    private readonly GetModDirectory _directory = new(pi);
    private readonly GetModList _mods = new(pi);
    private Func<nint, nint>? _resolve;

    public bool APIAvailable
    {
        get
        {
            _resolve = null;

            return _enabled.HasFunction && _enabled.InvokeFunc();
        }
    }

    public nint GetActorFromDrawObject(nint drawObject) => (_resolve ??= _getActor.Invoke())(drawObject);

    public string? ModDirectory
    {
        get
        {
            try
            {
                return _directory.Invoke();
            }
            catch (IpcNotReadyError)
            {
                return null;
            }
        }
    }

    public string? GetModName(string directory)
    {
        try
        {
            using var mods = new ModManagerWrapper();
            if (mods.Reconnect(pi))
            {
                int index = mods.IndexByName((directory, string.Empty));

                if (index >= 0)
                {
                    var (id, name) = mods.NameByIndex(index);
                    if (string.Equals(id, directory, StringComparison.OrdinalIgnoreCase))
                    {
                        return name;
                    }
                }
            }

            return _mods.Invoke().FirstOrDefault(mod => string.Equals(mod.Key, directory, StringComparison.OrdinalIgnoreCase)).Value;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not read the Penumbra mod name");

            return null;
        }
    }
}