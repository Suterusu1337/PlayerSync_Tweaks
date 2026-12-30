using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using System;

namespace PlayerSyncTweaks.Interop;

internal static class HookExtensions
{
    public static bool TrySetEnabled<T>(this Hook<T>? hook, bool enabled, IPluginLog logger, string? name = null) where T : Delegate
    {
        if (hook == null || hook.IsDisposed)
        {
            return false;
        }

        try
        {
            if (enabled)
            {
                hook.Enable();
            }
            else
            {
                hook.Disable();
            }

            return hook.IsEnabled == enabled;
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Could not set {hook} to enabled: {enabled}.", name ?? typeof(T).Name, enabled);

            return false;
        }
    }
}