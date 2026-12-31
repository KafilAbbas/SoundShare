namespace SoundShare.Engine.Models;

public sealed record AudioInputInfo(
    string Id,
    string Name,
    bool IsDefault,
    int SampleRate,
    int Channels)
{
    public string SpecLabel => $"{SampleRate / 1000.0:0.#} kHz · {(Channels == 1 ? "Mono" : "Stereo")}";

    public override string ToString() => $"{Name} · {(Channels == 1 ? "Mono" : "Stereo")}";
}
