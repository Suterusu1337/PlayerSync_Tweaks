using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using System;

namespace PlayerSyncTweaks.Interop.Mitigations;

internal sealed unsafe class ShaderBufferGuard : IDisposable
{
    private delegate byte PrepareDrawDelegate(byte* context, nint draw);

    private readonly IPluginLog _logger;
    private long _caughtCount;
    private long _nextLogTickMs;

    // 2026.11.25.0000.0000: PrepareDraw (+0x23C620) calls the resource packer (+0x23CB80).
    [Signature("48 89 5C 24 10 48 89 6C 24 18 56 57 41 57 48 83 EC 30 48 8B 81 58 08 00 00", DetourName = nameof(PrepareDrawDetour))]
    private readonly Hook<PrepareDrawDelegate>? _hook = null;

    public ShaderBufferGuard(IPluginLog logger, IGameInteropProvider gameInteropProvider, ISigScanner sigScanner)
    {
        _logger = logger;
        try
        {
            gameInteropProvider.InitializeFromAttributes(this);

            // Verify PrepareDraw from shader selection through the constant-buffer loop.
            const int start = 0x78;
            const int end = 0x5CD;
            const string expectedHash = "20DAA6C9B2D1070749A2775336A7768D88965943FB09356B9FF6780E673FE2D5";
            if (_hook != null && MitigationUtils.MatchesCode(sigScanner, _hook.Address, end - start, expectedHash, start))
            {
                _logger.Information("ShaderBufferGuard resolved at 0x{Address:X}.", _hook.Address);

                return;
            }

            _logger.Warning("ShaderBufferGuard is inactive. The renderer signature or shader layout has changed.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "ShaderBufferGuard could not initialize and is inactive.");
        }

        _hook?.Dispose();
        _hook = null;
    }

    public bool? IsEnabled => _hook?.IsEnabled;

    public bool TrySetEnabled(bool enabled) => _hook.TrySetEnabled(enabled, _logger, nameof(ShaderBufferGuard));

    public void Dispose() => _hook?.Dispose();

    private byte PrepareDrawDetour(byte* context, nint draw)
    {
        var shader = GetPixelShader(context);
        if (shader != null && shader->ConstantBuffers != null)
        {
            // The context holds 256 buffer pointers at 0x940, followed by samplers at 0x1140.
            var buffers = (nint*)(context + 0x940);
            foreach (ref readonly var entry in shader->ConstantBuffersSpan)
            {
                if (entry.Id < 256 && buffers[entry.Id] == 0)
                {
                    LogMissingBuffer(entry.Id);

                    return 0;
                }
            }
        }

        return _hook!.Original(context, draw);
    }

    private static PVShader* GetPixelShader(byte* context)
    {
        var node = *(byte**)(context + 0x8B8);
        if (node == null)
        {
            return *(PVShader**)(context + 0x880);
        }

        // A shader node overrides the direct binding. Its runtime pass table is inline and differs from the ShaderNode layout in ClientStructs.
        var package = *(ShaderPackage**)node;
        if (package == null)
        {
            return null;
        }

        int pass = context[0x0B] & 0x0F;
        var remap = *(int**)((byte*)package + 0x170);
        if (remap != null)
        {
            pass = remap[pass];
        }

        if ((uint)pass >= 0x18)
        {
            return null;
        }

        int index = (sbyte)node[8 + pass];
        if (index < 0 || index >= node[0x20])
        {
            return null;
        }

        var shaderIndex = *(ushort*)(node + 0x2A + index * 8);
        ref var shaders = ref package->PixelShaders.Vector;
        if (shaders.First == null || shaderIndex >= shaders.Last - shaders.First)
        {
            return null;
        }

        return (PVShader*)shaders.First[shaderIndex].Value;
    }

    private void LogMissingBuffer(uint id)
    {
        if (MitigationUtils.ShouldLog(ref _caughtCount, ref _nextLogTickMs, out var count))
        {
            _logger.Warning("Skipped a draw with missing pixel shader constant buffer 0x{BufferId:X} (total skipped: {Count}).", id, count);
        }
    }
}
