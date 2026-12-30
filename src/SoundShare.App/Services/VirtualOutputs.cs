using SoundShare.Engine.Models;

namespace SoundShare.App.Services;

public static class VirtualOutputs
{
    private static readonly string[] OurMarkers = { "soundshare", "scream" };

    private static readonly string[] CompatibleMarkers =
    {
        "soundshare", "scream", "cable input", "vb-audio", "voicemeeter", "virtual audio", "fxsound", "virtual speaker"
    };

    public static bool IsOurs(AudioEndpointInfo device) =>
        Contains(device.Name, OurMarkers) || Contains(device.Id, OurMarkers);

    public static bool IsCompatible(AudioEndpointInfo device) =>
        device.Kind == AudioEndpointKind.Virtual || Contains(device.Name, CompatibleMarkers);

    public static string Describe(AudioEndpointInfo device) =>
        IsOurs(device) ? "SoundShare driver" : $"{device.Name}";

    private static bool Contains(string value, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
