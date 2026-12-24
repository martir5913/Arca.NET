using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Arca.Core.Services;

public sealed class AppSettings
{
    // Auto-Backup Settings
    public bool AutoBackupEnabled { get; set; } = true;
    public int AutoBackupIntervalHours { get; set; } = 6; // Default: 6 hours
    public int MaxAutoBackupSnapshots { get; set; } = 15;
    public string? CustomBackupDirectory { get; set; }

    // Export Settings
    public string? DefaultExportDirectory { get; set; }

    // Language / Localization
    public string Language { get; set; } = "es"; // "es" or "en"

    // General App Behavior
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AuditLoggingEnabled { get; set; } = true;

    // Security & IPC Access Control
    public bool AllowIisUsersOnPipe { get; set; } = true;
    public List<string> AdditionalAllowedPipeAccounts { get; set; } = new();
    public bool SingleServerInstancePerMachine { get; set; } = false;
    public int AuditRetentionDays { get; set; } = 90;
    public int ClipboardClearSeconds { get; set; } = 30;

    // Windows Service (24/7) & DPAPI Auto-Unseal
    public bool AutoUnsealEnabled { get; set; } = false;
    public string? ServiceVaultDirectory { get; set; }
    public string ServiceStartupMode { get; set; } = "auto"; // "auto", "delayed-auto", "demand"
    public bool PauseEmbeddedServerWhenServiceActive { get; set; } = false;
}

public sealed class SettingsService
{
    private readonly string _settingsFilePath;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppSettings Current { get; private set; }

    public SettingsService(string? baseDirectory = null)
    {
        var appData = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Arca");

        Directory.CreateDirectory(appData);
        _settingsFilePath = Path.Combine(appData, "settings.json");
        Current = Load();
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null)
                {
                    Current = settings;
                    return Current;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsService] Error reading settings: {ex.Message}");
        }

        Current = new AppSettings();
        return Current;
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Current = settings;
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsFilePath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsService] Error saving settings: {ex.Message}");
        }
    }

    public async Task SaveAsync(AppSettings settings)
    {
        try
        {
            Current = settings;
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(_settingsFilePath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsService] Error saving settings: {ex.Message}");
        }
    }
}
