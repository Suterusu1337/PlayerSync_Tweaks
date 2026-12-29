using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.Graphics.Vfx;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using PlayerSyncTweaks.Interop.Ipc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks.Interop.Mitigations;

internal sealed partial class VfxPoolGuard : IDisposable
{
    private const int BlockSize = 0x500;
    private const int SharedMethodIndex = 13;

    // Resolve field offsets once. Taking a field address on a stale pointer can fault before ReadProcessMemory runs
    private static readonly nint ObjectIndexOffset = Marshal.OffsetOf<GameObject>(nameof(GameObject.ObjectIndex));
    private static readonly nint SlotCountOffset = Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.SlotCount));
    private static readonly nint SlotsOffset = Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.VfxResourceInstances));
    private static unsafe readonly nint SceneResourceOffset = Marshal.OffsetOf<VfxObject>(nameof(VfxObject.VfxResourceInstance)) - sizeof(DrawObject);
    private static readonly nint ActorResourceOffset = Marshal.OffsetOf<ActorEffect>(nameof(ActorEffect.Resource));
    private static readonly nint GearInstanceIdOffset = Marshal.OffsetOf<GearEffect>(nameof(GearEffect.InstanceId));
    private static readonly nint ResourceObjectOffset = Marshal.OffsetOf<VfxResourceInstance>(nameof(VfxResourceInstance.VfxResourceObject));
    private static readonly nint ResourceHandleOffset = Marshal.OffsetOf<VfxResourceObject>(nameof(VfxResourceObject.ApricotResourceHandle));

    private readonly IPluginLog _logger;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly ICondition _condition;
    private readonly IpcManager _ipc;
    private readonly IpcCallerPenumbra _penumbra;
    private CancellationTokenSource? _checks;
    private readonly Lock _reportLock = new();
    private int _sample;
    private string? _lastLocalEffect;

    // Apricot computes allocated bytes as (capacity - free) * 0x500
    [Signature("8B 05 ?? ?? ?? ?? 2B 05 ?? ?? ?? ?? 8D 04 80 C1 E0 08 C3", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _capacity = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 07 48 8D 87 4C 02 00 00 4C 89 A7 28 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _instanceTable = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 45 33 F6 48 8D 0D ?? ?? ?? ?? 48 89 03 4C 89 B3 F8 03 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _quadTable = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 B3 B8 01 00 00 48 89 03 48 8D 05 ?? ?? ?? ?? 48 89 83 B0 01 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _actorListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 87 90 00 00 00 48 8D 05 ?? ?? ?? ?? 66 C7 87 4C 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _sceneListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 AF A0 00 00 00 48 89 87 C0 00 00 00 48 89 AF A8 00 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _gearListener = 0;

    internal VfxPoolGuard(IPluginLog logger, IGameInteropProvider interop, IFramework framework, IObjectTable objects, ICondition condition, IpcManager ipc, IpcCallerPenumbra penumbra)
    {
        _logger = logger;
        _framework = framework;
        _objects = objects;
        _condition = condition;
        _ipc = ipc;
        _penumbra = penumbra;
        try
        {
            interop.InitializeFromAttributes(this);
            if (_capacity != 0 && _instanceTable != 0 && _quadTable - _instanceTable == 0x34A8 && _actorListener != 0 && _sceneListener != 0 && _gearListener != 0)
            {
                IsEnabled = false;

                return;
            }

            _logger.Warning("VFX pool guard is inactive because the Apricot layout could not be verified");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "VFX pool guard could not initialize and is inactive");
        }
    }

    public bool? IsEnabled { get; private set; }
    public string? PoolUsageText { get; private set; }

    public bool TrySetEnabled(bool enabled)
    {
        if (!IsEnabled.HasValue)
        {
            return false;
        }

        if (IsEnabled == enabled)
        {
            return true;
        }

        if (enabled)
        {
            _checks = new();
            _ = _framework.RunOnTick(CheckPool, TimeSpan.FromSeconds(1), cancellationToken: _checks.Token);
        }
        else
        {
            _checks?.Cancel();
            _checks?.Dispose();
            _checks = null;
            PoolUsageText = null;
            _lastLocalEffect = null;
        }

        IsEnabled = enabled;

        return true;
    }

    public void Dispose() => TrySetEnabled(false);

    private void CheckPool()
    {
        if (_checks == null)
        {
            return;
        }

        bool skip = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51] || _condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.OccupiedInCutSceneEvent];
        _ = _framework.RunOnTick(CheckPool, TimeSpan.FromSeconds(skip ? 1 : 10), cancellationToken: _checks.Token);
        if (skip)
        {
            return;
        }

        try
        {
            CheckUsage();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not check VFX pool usage");
        }
    }

    private unsafe void CheckUsage()
    {
        int sample;
        lock (_reportLock)
        {
            sample = ++_sample;
        }

        var header = (ApricotPool*)(_capacity - ApricotPool.CapacityOffset);
        int capacity = header->Capacity;
        int free = header->Free;
        nint pool = header->Blocks;
        bool validPool = capacity > 0 && pool != 0 && free >= 0 && free <= capacity;
        PoolUsageText = validPool ? $"{capacity - free:N0} / {capacity:N0} blocks ({(capacity - free) / (double)capacity:P1})" : null;

        // At 95% utilization at most one twentieth of the blocks are free
        if (!validPool || free > capacity / 20 || !_penumbra.APIAvailable)
        {
            _lastLocalEffect = null;

            return;
        }

        var localPlayer = _objects.LocalPlayer?.Address ?? 0;
        var actors = new Dictionary<nint, string>();
        var effects = new List<(string? Uid, string File, int Blocks)>();
        foreach (var (instance, blocks) in CountBlocks(pool, capacity))
        {
            var root = (ApricotBlock*)instance;
            nint address = root->Listener;
            if (address == 0)
            {
                continue;
            }

            // If a listener was released during the scan, the remaining actors cannot be ranked reliably
            var listener = Read<ApricotListener>(address);
            if (listener.VTable == 0)
            {
                return;
            }

            var (actor, resource) = GetEffectSource(root->InstanceId, address, in listener);
            if (actor == 0)
            {
                continue;
            }

            string? uid = null;
            if (actor != localPlayer)
            {
                if (!actors.TryGetValue(actor, out uid))
                {
                    uid = _ipc.Tweaks?.GetPairUid(Read<ushort>(actor + ObjectIndexOffset), actor) ?? string.Empty;
                    actors[actor] = uid;
                }

                if (uid.Length == 0)
                {
                    continue;
                }
            }

            effects.Add((uid, GetEffectFile(resource), blocks));
        }

        var token = _checks?.Token ?? CancellationToken.None;
        _ = Task.Run(() => ReportUsageAsync(effects, capacity, free, sample, token), token);
    }

    private async Task ReportUsageAsync(List<(string? Uid, string File, int Blocks)> effects, int capacity, int free, int sample, CancellationToken token)
    {
        try
        {
            var largest = effects.GroupBy(effect => effect.Uid)
                .Select(group => new
                {
                    Uid = group.Key,
                    Blocks = group.Sum(effect => effect.Blocks),
                    Effect = group.GroupBy(effect => effect.File).Select(file => (File: file.Key, Blocks: file.Sum(effect => effect.Blocks))).MaxBy(effect => effect.Blocks)
                })
                .Where(item => item.Uid != null || Path.IsPathFullyQualified(item.Effect.File) && item.Effect.File.EndsWith(".avfx", StringComparison.Ordinal))
                .MaxBy(item => item.Blocks);

            lock (_reportLock)
            {
                if (token.IsCancellationRequested || sample != _sample)
                {
                    return;
                }

                string? local = largest is { Uid: null } ? largest.Effect.File : null;
                if (local != null && string.Equals(local, _lastLocalEffect, StringComparison.Ordinal))
                {
                    return;
                }

                _lastLocalEffect = local;
            }

            if (largest == null)
            {
                return;
            }

            var file = largest.Effect.File;
            string message;
            if (largest.Uid == null)
            {
                _logger.Warning("VFX pool {used}/{capacity}, local player with {blocks} blocks, {effectBlocks} from {file}", capacity - free, capacity, largest.Blocks, largest.Effect.Blocks, file);
                var effect = Path.GetFileName(file);
                var modRoot = _penumbra.ModDirectory?.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
                if (!string.IsNullOrEmpty(modRoot) && file.StartsWith(modRoot + "/", StringComparison.OrdinalIgnoreCase) && file[(modRoot.Length + 1)..].Split('/', 2) is [var directory, _])
                {
                    var modName = _penumbra.GetModName(directory);
                    if (!string.IsNullOrWhiteSpace(modName))
                    {
                        effect = $"{effect} from {modName}";
                    }
                }

                message = $"VFX pool at {(capacity - free) / (double)capacity:P1}. Your modded effect {effect} may be responsible. Check /xllog for details.";
            }
            else
            {
                if (string.IsNullOrEmpty(file))
                {
                    return;
                }

                var uid = largest.Uid;
                var name = await _framework.RunOnFrameworkThread(() => token.IsCancellationRequested || sample != _sample ? null : _ipc.Tweaks?.CyclePause(uid, file)).ConfigureAwait(false);
                if (string.IsNullOrEmpty(name))
                {
                    return;
                }

                if (_framework.IsInFrameworkUpdateThread)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }

                _logger.Warning("VFX pool {used}/{capacity}, cycling {uid} with {blocks} blocks, {effectBlocks} from {file}",
                    capacity - free, capacity, uid, largest.Blocks, largest.Effect.Blocks, file);
                message = $"VFX pool at {(capacity - free) / (double)capacity:P1}. Cycling pause for {name} ({uid}). Check /xllog for details.";
            }

            if (!token.IsCancellationRequested && sample == Volatile.Read(ref _sample))
            {
                _ipc.SendNotification("VFX pool usage", message, NotificationType.Error, nameof(VfxPoolGuard), largest.Uid);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not report VFX pool usage");
        }
    }

    // This nonsense is why we can't have nice things
    private unsafe Dictionary<nint, int> CountBlocks(nint pool, int capacity)
    {
        var counts = new Dictionary<nint, int>();
        nint end = pool + (nint)capacity * BlockSize;
        for (var block = (ApricotBlock*)pool; (nint)block < end; block++)
        {
            // Free slots contain a free list index. Live Apricot instances share virtual method 13
            nint table = block->VTable;
            nint type = table - _instanceTable;
            if (type is < -0x120 or > 0x3BD8 || ((nint*)table)[SharedMethodIndex] != ((nint*)_instanceTable)[SharedMethodIndex])
            {
                continue;
            }

            // Every emitter and particle points to its owning AVFX instance in the same pool
            nint instance = block->Instance;
            if (instance < pool || instance >= end || (instance - pool) % BlockSize != 0 || ((ApricotBlock*)instance)->VTable != _instanceTable)
            {
                continue;
            }

            // Game build 2026.11.25. Each vtable offset identifies where the instance stores its extra pool allocation
            nint* buffers = type switch
            {
                0 => &block->InstanceBuffer,
                0x17B8 => &block->LightBuffer,
                0x2890 or 0x2C98 or 0x2DF0 or 0x34A8 or 0x3A80 => &block->Buffer3F8,
                0x30A0 => &block->Buffer400,
                0x29E8 or 0x3918 => &block->Buffer410,
                0x2F48 => &block->Buffer418,
                0x37B8 => &block->Buffer420,
                0x31F8 => &block->FirstBuffer,
                _ => null,
            };

            int blocks = 1;
            if (buffers != null)
            {
                // The particle with its buffer at 0x430 can also allocate up to three more
                int count = buffers == &block->FirstBuffer ? 1 + Math.Clamp(block->ExtraBufferCount, 0, 3) : 1;
                for (int i = 0; i < count; i++)
                {
                    var buffer = buffers[i];
                    // The light points 0x130 bytes into its allocation
                    if (buffers == &block->LightBuffer)
                    {
                        buffer -= ApricotBlock.LightOffset;
                    }

                    if (buffer >= pool && buffer < end && (buffer - pool) % BlockSize == 0)
                    {
                        blocks++;
                    }
                }
            }

            counts[instance] = counts.GetValueOrDefault(instance) + blocks;
        }

        return counts;
    }

    private unsafe (nint Actor, nint Resource) GetEffectSource(int instanceId, nint address, in ApricotListener listener)
    {
        if (listener.VTable == _gearListener)
        {
            // Equipment slots share one CharacterBase listener. The upper 32 bits of each effect handle identify its instance
            var model = listener.DrawObject;
            var actor = _penumbra.GetActorFromDrawObject(model);
            var slots = Read<nint>(model + SlotsOffset);
            int count = Read<int>(model + SlotCountOffset);
            for (int i = 0; i < count && i < 64; i++)
            {
                var resource = Read<nint>(slots + i * sizeof(nint));
                if (resource != 0 && Read<int>(resource + GearInstanceIdOffset) == instanceId)
                {
                    return (actor, resource);
                }
            }

            return (actor, 0);
        }

        if (listener.VTable != _actorListener && listener.VTable != _sceneListener)
        {
            return default;
        }

        // The caster can be an object table index or a draw object
        int index = listener.CasterIndex;
        var caster = listener.CasterType == 0 && index is >= 0 and < 200 && _objects[index] is ICharacter character && character.IsValid() ? character.Address : 0;
        if (caster == 0)
        {
            caster = _penumbra.GetActorFromDrawObject(listener.DrawObject);
        }

        // VfxData starts with its listener. VfxObject embeds it immediately after DrawObject
        return (caster, Read<nint>(address + (listener.VTable == _actorListener ? ActorResourceOffset : SceneResourceOffset)));
    }

    private static unsafe string GetEffectFile(nint resource)
    {
        var data = Read<nint>(resource + ResourceObjectOffset);
        var handle = Read<nint>(data + ResourceHandleOffset);
        var name = Read<ApricotResourceHandle>(handle).FileName;
        if (name.Length is 0 or > 1024 || name.Length > name.Capacity)
        {
            return string.Empty;
        }

        byte* bytes = stackalloc byte[(int)name.Length];
        if (ReadProcessMemory(-1, (nint)name.RepresentativePointer, bytes, (nuint)name.Length, 0) == 0)
        {
            return string.Empty;
        }

        var path = new ReadOnlySpan<byte>(bytes, (int)name.Length);

        return Encoding.UTF8.GetString(path[(path.LastIndexOf((byte)'|') + 1)..]).Replace('\\', '/').ToLowerInvariant();
    }

    // Listeners and resources can be released independently of the pool, do not call through a sampled pointer as it could crash the game if it's invalid
    private static unsafe T Read<T>(nint address) where T : unmanaged
    {
        T value;

        return address != 0 && ReadProcessMemory(-1, address, &value, (nuint)sizeof(T), 0) != 0 ? value : default;
    }

    // don't remove this, Dalamud's SafeMemory.Read calls the same Windows API at the cost of additional memory allocations
    [LibraryImport("kernel32.dll")]
    private static unsafe partial int ReadProcessMemory(nint process, nint address, void* buffer, nuint size, nint bytesRead);

    [StructLayout(LayoutKind.Explicit)]
    private struct ApricotPool
    {
        public const int CapacityOffset = 0xC;

        [FieldOffset(0x00)] public int Free;
        [FieldOffset(0x04)] public nint Blocks;
        [FieldOffset(CapacityOffset)] public int Capacity;
    }

    [StructLayout(LayoutKind.Explicit, Size = BlockSize)]
    private struct ApricotBlock
    {
        public const int LightOffset = 0x130;

        [FieldOffset(0x000)] public nint VTable;
        [FieldOffset(0x1F8)] public nint Instance;
        [FieldOffset(0x228)] public nint InstanceBuffer;
        [FieldOffset(0x230)] public nint LightBuffer;
        [FieldOffset(0x270)] public nint Listener;
        [FieldOffset(0x3F8)] public nint Buffer3F8;
        [FieldOffset(0x400)] public nint Buffer400;
        [FieldOffset(0x410)] public nint Buffer410;
        [FieldOffset(0x418)] public nint Buffer418;
        [FieldOffset(0x420)] public nint Buffer420;
        [FieldOffset(0x428)] public int ExtraBufferCount;
        [FieldOffset(0x430)] public nint FirstBuffer;
        [FieldOffset(0x480)] public int InstanceId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ApricotListener
    {
        [FieldOffset(0x000)] public nint VTable;
        [FieldOffset(0x008)] public nint DrawObject;
        [FieldOffset(0x050)] public int CasterType;
        [FieldOffset(0x058)] public int CasterIndex;
    }

    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct ActorEffect
    {
        [FieldOffset(0x1B8)] public VfxResourceInstance* Resource;
    }

    // ClientStructs does not expose the effect handle on VfxResourceInstance
    [StructLayout(LayoutKind.Explicit)]
    private struct GearEffect
    {
        [FieldOffset(0x64)] public int InstanceId;
    }
}