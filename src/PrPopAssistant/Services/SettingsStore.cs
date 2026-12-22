using System.IO;
using System.Text;
using System.Text.Json;
using PrPopAssistant.Models;

namespace PrPopAssistant.Services;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SettingsFile
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrPopAssistant");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                string raw = File.ReadAllText(SettingsFile, Encoding.UTF8);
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
        File.WriteAllText(SettingsFile, json, Encoding.UTF8);
    }
}
