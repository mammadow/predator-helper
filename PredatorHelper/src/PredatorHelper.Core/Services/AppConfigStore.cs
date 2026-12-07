using System.Text.Json;
using System.Text.Json.Serialization;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services;

public sealed record ConfigLoadResult(
    AppConfig Config,
    bool RecoveredFromCorruption,
    string? CorruptBackupPath);

public sealed class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _configPath;
    private readonly object _sync = new();

    public AppConfigStore()
        : this(DefaultConfigPath)
    {
    }

    public AppConfigStore(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        _configPath = Path.GetFullPath(configPath);
    }

    public static string DefaultConfigPath
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = AppContext.BaseDirectory;
            }

            return Path.Combine(localAppData, "PredatorHelper", "config.json");
        }
    }

    public string ConfigPath => _configPath;

    public ConfigLoadResult Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_configPath))
            {
                return new ConfigLoadResult(
                    AppConfig.CreateDefault(),
                    RecoveredFromCorruption: false,
                    CorruptBackupPath: null);
            }

            AppConfig? loaded;
            try
            {
                using var stream = new FileStream(_configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                loaded = JsonSerializer.Deserialize<AppConfig>(stream, JsonOptions);
            }
            catch (JsonException)
            {
                return RecoverCorruptFile();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new ConfigLoadResult(
                    AppConfig.CreateDefault(),
                    RecoveredFromCorruption: false,
                    CorruptBackupPath: null);
            }

            if (!IsStructurallyValid(loaded))
            {
                return RecoverCorruptFile();
            }

            return new ConfigLoadResult(
                loaded!,
                RecoveredFromCorruption: false,
                CorruptBackupPath: null);
        }
    }

    public HardwareResult Save(AppConfig config)
    {
        if (config is null)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Configuration cannot be null.");
        }

        lock (_sync)
        {
            string? directory = Path.GetDirectoryName(_configPath);
            string tempPath = _configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, config, JsonOptions);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _configPath, overwrite: true);
                return HardwareResult.Ok();
            }
            catch (UnauthorizedAccessException ex)
            {
                TryDeleteFile(tempPath);
                return HardwareResult.Fail(
                    HardwareStatus.AccessDenied,
                    $"Access denied saving configuration '{_configPath}': {ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                TryDeleteFile(tempPath);
                return HardwareResult.Fail(
                    HardwareStatus.TransportError,
                    $"Failed to save configuration '{_configPath}': {ex.Message}");
            }
        }
    }

    private ConfigLoadResult RecoverCorruptFile()
    {
        string corruptPath = _configPath + ".corrupt";
        string? actualBackupPath = null;

        try
        {
            File.Move(_configPath, corruptPath, overwrite: true);
            actualBackupPath = corruptPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (File.Exists(corruptPath))
            {
                actualBackupPath = corruptPath;
            }
        }

        return new ConfigLoadResult(
            AppConfig.CreateDefault(),
            RecoveredFromCorruption: true,
            CorruptBackupPath: actualBackupPath);
    }

    private static bool IsStructurallyValid(AppConfig? config)
    {
        if (config is null ||
            config.SchemaVersion < 1 ||
            string.IsNullOrWhiteSpace(config.ActiveBaseScenarioId) ||
            config.Global is null ||
            config.Global.ModeLedRules is null ||
            config.ModeGpuOcDefaults is null ||
            config.Scenarios is null)
        {
            return false;
        }

        foreach (ScenarioProfile? scenario in config.Scenarios)
        {
            if (scenario is null ||
                string.IsNullOrWhiteSpace(scenario.Id) ||
                string.IsNullOrWhiteSpace(scenario.Name) ||
                scenario.Lighting is null ||
                scenario.Lighting.SoftwareEffectId is null ||
                scenario.LinkedExecutables is null ||
                (scenario.CustomFanCurve is not null &&
                 (scenario.CustomFanCurve.CpuPoints is null || scenario.CustomFanCurve.GpuPoints is null)))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
