using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoundShare.App.Services;

public sealed class DeviceSetting
{
    public bool Enabled { get; set; }
    public double Volume { get; set; } = 1.0;
    public int DelayMs { get; set; }
    public bool Muted { get; set; }
}

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string? SourceId { get; set; }

    public bool FollowDefault { get; set; }

    public bool MuteSource { get; set; }

    public Dictionary<string, DeviceSetting> Devices { get; set; } = new();

    private static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundShare");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
            }
        }
        catch
        {
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
        }
    }
}
