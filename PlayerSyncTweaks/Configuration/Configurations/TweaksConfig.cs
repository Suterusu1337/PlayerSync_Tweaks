using System;
using System.IO;

namespace PlayerSyncTweaks.Configuration.Configurations;

public sealed record TweaksConfig
{
    public bool PreventGameCullingOfDirectPairs { get; set; } = true;
    public bool EnableAnimationQueueGuard { get; set; } = true;
    public bool EnableShaderBufferGuard { get; set; } = true;
    public bool EnableVfxPoolGuard { get; set; } = true;
    public bool UseExperimentalAudio { get; set; } = true;
    public bool DebugDisableExperimentalAudioHooks { get; set; }
    public bool AutoPlaySongOnTrackSelection { get; set; }
    public bool DisableDjVisualEffects { get; set; }
    public bool MuteSyncDjAudio { get; set; }
    public bool IncludeTemporaryPenumbraSettings { get; set; } = true;
    public string[] AdditionalDjSoundFiles { get; set; } = ["dam.scd", "lolo.scd"];

    public bool IsDjSound(ReadOnlySpan<char> gamePath)
    {
        var name = Path.GetFileName(gamePath);
        if (!name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.StartsWith("bpm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var file in AdditionalDjSoundFiles ?? [])
        {
            if (name.Equals(file, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
