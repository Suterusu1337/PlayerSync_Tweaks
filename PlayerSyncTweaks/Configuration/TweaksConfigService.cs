using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using PlayerSyncTweaks.Configuration.Configurations;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerSyncTweaks.Configuration;

public sealed class TweaksConfigService(IDalamudPluginInterface pi, IPluginLog log) : IAsyncDisposable
{
    private const string ConfigName = "config.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(5));
    private volatile TweaksConfig _current = new();
    private TweaksConfig? _pending;
    private Task _worker = Task.CompletedTask;
    private DateTime _lastWriteTime;

    public event Action? GuardsChanged;
    public event Action? Reloaded;
    public TweaksConfig Current => _current;
    private string ConfigurationDirectory { get; set; } = string.Empty;
    private string ConfigurationPath => Path.Combine(ConfigurationDirectory, ConfigName);
    private string BackupFolder => Path.Combine(ConfigurationDirectory, "config_backup");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        cancellationToken.ThrowIfCancellationRequested();
        ConfigurationDirectory = pi.ConfigDirectory.FullName;
        var config = ReadConfig(ConfigurationPath, out var unavailable);
        if (config == null)
        {
            _current = Backups().Select(ReadConfig).FirstOrDefault(backup => backup != null) ?? _current;
            if (!unavailable)
            {
                Save();
                SavePending();
            }
        }
        else
        {
            _current = config;
            _lastWriteTime = File.GetLastWriteTimeUtc(ConfigurationPath);
        }

        _worker = PeriodicSaveCheck();
    }

    public void Save() => Interlocked.Exchange(ref _pending, Current with { });

    public async ValueTask DisposeAsync()
    {
        _timer.Dispose();
        await _worker.ConfigureAwait(false);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        SavePending();
    }

    private async Task PeriodicSaveCheck()
    {
        while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            try
            {
                CheckForUpdates();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Could not refresh Tweaks settings");
            }
        }
    }

    private void CheckForUpdates()
    {
        if (SavePending())
        {
            return;
        }

        var modified = File.GetLastWriteTimeUtc(ConfigurationPath);
        if (modified == _lastWriteTime)
        {
            return;
        }

        var updated = ReadConfig(ConfigurationPath, out var unavailable);
        if (!unavailable)
        {
            _lastWriteTime = modified;
        }

        if (updated != null && Volatile.Read(ref _pending) == null)
        {
            var previous = Current;
            _current = updated;
            Reloaded?.Invoke();

            if (previous.EnableAnimationQueueGuard != updated.EnableAnimationQueueGuard || previous.EnableShaderBufferGuard != updated.EnableShaderBufferGuard
                || previous.EnableVfxPoolGuard != updated.EnableVfxPoolGuard)
            {
                GuardsChanged?.Invoke();
            }
        }
    }

    private bool SavePending()
    {
        if (Interlocked.Exchange(ref _pending, null) is not { } config)
        {
            return false;
        }

        try
        {
            var temp = ConfigurationPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(config, JsonOptions));
            if (_lastWriteTime != default && File.Exists(ConfigurationPath))
            {
                Backup();
            }

            File.Move(temp, ConfigurationPath, true);
            _lastWriteTime = File.GetLastWriteTimeUtc(ConfigurationPath);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _pending, config, null);
            log.Warning(ex, "Could not save Tweaks settings");
        }

        return true;
    }

    private void Backup()
    {
        try
        {
            Directory.CreateDirectory(BackupFolder);
            File.Copy(ConfigurationPath, Path.Combine(BackupFolder, $"config.{DateTime.UtcNow:yyyyMMddHHmmssfffffff}.json"));
            foreach (var old in Backups().Skip(10))
            {
                File.Delete(old);
            }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not back up Tweaks settings");
        }
    }

    private string[] Backups() => Directory.Exists(BackupFolder) ? Directory.GetFiles(BackupFolder, "config.*.json").OrderDescending(StringComparer.Ordinal).ToArray() : [];

    private TweaksConfig? ReadConfig(string path) => ReadConfig(path, out _);

    private TweaksConfig? ReadConfig(string path, out bool unavailable)
    {
        unavailable = false;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<TweaksConfig>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            unavailable = ex is not JsonException;
            log.Warning(ex, "Could not read settings from {Path}", path);

            return null;
        }
    }
}
