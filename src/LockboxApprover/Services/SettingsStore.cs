using System.IO;
using System.Text;
using System.Text.Json;
using LockboxApprover.Models;

namespace LockboxApprover.Services;

public static class StoragePaths
{
    public static string DataDir
    {
        get
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(baseDir, "LockboxApprover");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string AuditFile => Path.Combine(DataDir, "audit.jsonl");
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(StoragePaths.SettingsFile))
            {
                string raw = File.ReadAllText(StoragePaths.SettingsFile, Encoding.UTF8);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(raw);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(StoragePaths.SettingsFile, json, Encoding.UTF8);
    }
}

public static class AuditLog
{
    private static readonly object Sync = new();

    public static void Append(AuditEntry entry)
    {
        string line = JsonSerializer.Serialize(entry);
        lock (Sync)
        {
            File.AppendAllText(StoragePaths.AuditFile, line + Environment.NewLine, Encoding.UTF8);
        }
    }
}
