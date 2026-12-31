using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoundShare.Engine.Dsp;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.Services;

public sealed class DeviceSetting
{
    public bool Enabled { get; set; }
    public double Volume { get; set; } = 1.0;
    public int DelayMs { get; set; }
    public bool Muted { get; set; }
    public string Role { get; set; } = nameof(OutputRole.Mirror);
}

public sealed class DspProfileSettings
{
    public bool Enabled { get; set; } = true;
    public string Profile { get; set; } = nameof(AudioProfile.Flat);
    public double BassDb { get; set; }
    public double DialogueDb { get; set; }
    public double TrebleDb { get; set; }
    public double StereoWidth { get; set; } = 1.0;
    public bool NightMode { get; set; }

    public DspSettings ToDspSettings()
    {
        if (!Enum.TryParse<AudioProfile>(Profile, ignoreCase: true, out var profile) || !Enum.IsDefined(profile))
        {
            profile = AudioProfile.Flat;
        }

        return new DspSettings(
            Enabled,
            profile,
            (float)BassDb,
            (float)DialogueDb,
            (float)TrebleDb,
            (float)StereoWidth,
            NightMode).Clamped();
    }

    public static DspProfileSettings FromDspSettings(DspSettings settings)
    {
        var clamped = settings.Clamped();
        return new DspProfileSettings
        {
            Enabled = clamped.Enabled,
            Profile = clamped.Profile.ToString(),
            BassDb = clamped.BassDb,
            DialogueDb = clamped.DialogueDb,
            TrebleDb = clamped.TrebleDb,
            StereoWidth = clamped.StereoWidth,
            NightMode = clamped.NightMode
        };
    }
}

public sealed class SpatialProfileSettings
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = nameof(SpatialMode.Virtual714);
    public double RoomSize { get; set; } = 0.35;

    public SpatialSettings ToSpatialSettings()
    {
        if (!Enum.TryParse<SpatialMode>(Mode, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            mode = SpatialMode.Virtual714;
        }

        return new SpatialSettings(Enabled, mode, (float)RoomSize).Clamped();
    }

    public static SpatialProfileSettings FromSpatialSettings(SpatialSettings settings)
    {
        var clamped = settings.Clamped();
        return new SpatialProfileSettings
        {
            Enabled = clamped.Enabled,
            Mode = clamped.Mode.ToString(),
            RoomSize = clamped.RoomSize
        };
    }
}

public sealed class NetworkStreamSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 48100;
    public string Role { get; set; } = nameof(OutputRole.Mirror);
}

public sealed class RelayServerSettings
{
    public int Port { get; set; } = 48200;
    public string? Password { get; set; }
    public string? Pin { get; set; } // legacy fallback for older settings.json
    public string? LastConnectHost { get; set; }
    public int LastConnectPort { get; set; } = 48200;
    public bool FanOutBluetoothOnClient { get; set; }
}

public sealed class RoomNodeSetting
{
    public string Label { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public string Role { get; set; } = nameof(OutputRole.Mirror);
    public int DelayMs { get; set; }
    public float GainTrim { get; set; } = 1.0f;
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

    public Dictionary<string, double> RaisedVolumes { get; set; } = new();

    public DspProfileSettings Dsp { get; set; } = new();

    public SpatialProfileSettings Spatial { get; set; } = new();

    public NetworkStreamSettings Network { get; set; } = new();

    public RelayServerSettings Relay { get; set; } = new();

    public Dictionary<string, DeviceSetting> Devices { get; set; } = new();

    public Dictionary<string, RoomNodeSetting> RoomNodes { get; set; } = new();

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
        catch (Exception ex)
        {
            Debug.WriteLine($"[AppSettings] Load failed: {ex.Message}");
        }

        return new AppSettings();
    }

    public void Save()
    {
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(Folder);
            tempPath = Path.Combine(Folder, $"settings.{Environment.ProcessId}.tmp");
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, Options));
            File.Move(tempPath, FilePath, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AppSettings] Save failed: {ex.Message}");
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }
}
