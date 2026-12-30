namespace SoundShare.Engine.Models;

public enum AudioEndpointKind
{
    Speakers,
    Headphones,
    Headset,
    BluetoothHeadphones,
    BluetoothSpeaker,
    Hdmi,
    Usb,
    Virtual,
    Other
}

public sealed record AudioEndpointInfo(
    string Id,
    string Name,
    AudioEndpointKind Kind,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    bool IsFloat,
    bool IsDefault)
{
    public bool IsBluetooth => Kind is AudioEndpointKind.BluetoothHeadphones
        or AudioEndpointKind.BluetoothSpeaker
        or AudioEndpointKind.Headset;

    public string KindLabel => Kind switch
    {
        AudioEndpointKind.Headphones => "Wired headphones",
        AudioEndpointKind.Headset => "Bluetooth headset",
        AudioEndpointKind.BluetoothHeadphones => "Bluetooth headphones",
        AudioEndpointKind.BluetoothSpeaker => "Bluetooth speaker",
        AudioEndpointKind.Hdmi => "HDMI / display audio",
        AudioEndpointKind.Usb => "USB audio",
        AudioEndpointKind.Virtual => "Virtual device",
        AudioEndpointKind.Speakers => "Speakers",
        _ => "Audio device"
    };

    public string ChannelLabel => Channels switch
    {
        1 => "Mono",
        2 => "Stereo",
        _ => $"{Channels} ch"
    };

    public string SpecLabel => $"{SampleRate / 1000.0:0.#} kHz · {ChannelLabel}";
}
