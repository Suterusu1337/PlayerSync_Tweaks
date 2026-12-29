using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using PlayerSyncTweaks.Configuration;
using PlayerSyncTweaks.Interop.Ipc;
using System;

namespace PlayerSyncTweaks.Interop;

internal sealed unsafe class DisplayCullingManager : IDisposable
{
    private const byte PreferredPriority = 2;
    private readonly IFramework _framework;
    private readonly TweaksConfigService _config;
    private readonly Func<ulong, bool> _isDirectPair;
    private readonly IpcManager _ipc;

    private delegate byte CalculateTargetStatusDelegate(TargetStatusContainer* container);

    [Signature("48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 40 48 8B 35 ?? ?? ?? ?? 48 8B F9 48 8B 49 08 45 33 C0", DetourName = nameof(CalculateTargetStatusDetour))]
    private readonly Hook<CalculateTargetStatusDelegate>? _hook = null;

    internal bool Available => _hook?.IsEnabled == true;

    internal DisplayCullingManager(IFramework framework, IGameInteropProvider interop, TweaksConfigService config, IPluginLog log, Func<ulong, bool> isDirectPair, IpcManager ipc)
    {
        _ipc = ipc;
        _framework = framework;
        _config = config;
        _isDirectPair = isDirectPair;
        try
        {
            interop.InitializeFromAttributes(this);
            _hook?.Enable();
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Display priority unavailable");
        }
    }

    public void Dispose() => _hook?.Dispose();

    private byte CalculateTargetStatusDetour(TargetStatusContainer* container) => GetDisplayPriority(container, _hook!.Original(container));

    private byte GetDisplayPriority(TargetStatusContainer* container, byte priority)
    {
        bool direct = _config.Current.PreventGameCullingOfDirectPairs;
        var priorityPair = _ipc.PriorityPair;
        if (priority <= PreferredPriority || !direct && priorityPair == null || !_framework.IsInFrameworkUpdateThread)
        {
            return priority;
        }

        var character = container->OwnerObject;
        if (character == null || character->GameObject.ObjectKind != ObjectKind.Pc || character->GameObject.ObjectIndex >= 200)
        {
            return priority;
        }

        return direct && _isDirectPair(character->ContentId) || priorityPair?.Invoke(character->ContentId) == true ? PreferredPriority : priority;
    }
}