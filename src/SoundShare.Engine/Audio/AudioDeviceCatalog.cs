using NAudio.CoreAudioApi;
using SoundShare.Engine.Models;

namespace SoundShare.Engine.Audio;

public static class AudioDeviceCatalog
{
    private static readonly Guid DevicePropertyKey = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    public static IReadOnlyList<AudioEndpointInfo> EnumerateRenderDevices(out string? defaultId)
    {
        defaultId = null;
        var results = new List<AudioEndpointInfo>();

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch
        {
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var format = device.AudioClient.MixFormat;
                results.Add(new AudioEndpointInfo(
                    device.ID,
                    device.FriendlyName,
                    Classify(device.ID, device.FriendlyName, ReadEnumeratorName(device)),
                    format.SampleRate,
                    format.Channels,
                    format.BitsPerSample,
                    PcmConvert.IsFloat(format),
                    string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
            }
            catch
            {
            }
            finally
            {
                device.Dispose();
            }
        }

        return results;
    }

    public static IReadOnlyList<AudioInputInfo> EnumerateCaptureDevices(out string? defaultId)
    {
        defaultId = null;
        var results = new List<AudioInputInfo>();

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch
        {
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            try
            {
                var format = device.AudioClient.MixFormat;
                results.Add(new AudioInputInfo(
                    device.ID,
                    device.FriendlyName,
                    string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                    format.SampleRate,
                    format.Channels));
            }
            catch
            {
            }
            finally
            {
                device.Dispose();
            }
        }

        return results;
    }

    public static AudioInputInfo? FindCompanionMicrophone(IReadOnlyList<AudioInputInfo> inputs, string renderDeviceName)
    {
        var core = CoreName(renderDeviceName);
        if (string.IsNullOrWhiteSpace(core))
        {
            return null;
        }

        foreach (var input in inputs)
        {
            if (input.Name.Contains(core, StringComparison.OrdinalIgnoreCase))
            {
                return input;
            }
        }

        return null;
    }

    internal static string CoreName(string name)
    {
        var open = name.IndexOf('(');
        var close = name.LastIndexOf(')');
        if (open >= 0 && close > open)
        {
            return name[(open + 1)..close].Trim();
        }

        return name.Trim();
    }

    private static string ReadEnumeratorName(MMDevice device)
    {
        try
        {
            var key = new PropertyKey(DevicePropertyKey, 24);
            return device.Properties[key].Value as string ?? string.Empty;
        }
        catch
        {
        }

        return string.Empty;
    }

    internal static AudioEndpointKind Classify(string id, string name, string enumeratorName)
    {
        var upperId = id.ToUpperInvariant();
        var upperEnumerator = enumeratorName.ToUpperInvariant();
        var lowerName = name.ToLowerInvariant();

        var headphoneWord = lowerName.Contains("headphone")
            || lowerName.Contains("headset")
            || lowerName.Contains("earbud")
            || lowerName.Contains("buds")
            || lowerName.Contains("airpod")
            || lowerName.Contains("wh-")
            || lowerName.Contains("wf-");

        var bluetooth = upperId.Contains("BTHENUM") || upperEnumerator.Contains("BTHENUM") || upperEnumerator.Contains("BTHHFENUM");
        var handsFree = upperId.Contains("BTHHFENUM") || upperEnumerator.Contains("BTHHFENUM") || lowerName.Contains("hands-free");

        if (bluetooth)
        {
            return handsFree
                ? AudioEndpointKind.Headset
                : headphoneWord
                    ? AudioEndpointKind.BluetoothHeadphones
                    : AudioEndpointKind.BluetoothSpeaker;
        }

        if (lowerName.Contains("virtual") || lowerName.Contains("vb-audio") || lowerName.Contains("voicemeeter")
            || lowerName.Contains("cable") || lowerName.Contains("null") || lowerName.Contains("soundshare")
            || lowerName.Contains("scream"))
        {
            return AudioEndpointKind.Virtual;
        }

        if (upperId.Contains("USB") || lowerName.Contains("usb"))
        {
            return AudioEndpointKind.Usb;
        }

        if (lowerName.Contains("hdmi") || lowerName.Contains("display") || lowerName.Contains("nvidia")
            || lowerName.Contains("amd high definition"))
        {
            return AudioEndpointKind.Hdmi;
        }

        if (headphoneWord)
        {
            return AudioEndpointKind.Headphones;
        }

        if (lowerName.Contains("speaker"))
        {
            return AudioEndpointKind.Speakers;
        }

        return AudioEndpointKind.Other;
    }
}
