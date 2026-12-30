using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;

var silent = args.Contains("--silent", StringComparer.OrdinalIgnoreCase);
var idle = args.Contains("--idle", StringComparer.OrdinalIgnoreCase);
var audible = args.Contains("--audible", StringComparer.OrdinalIgnoreCase);
var trace = args.Contains("--trace", StringComparer.OrdinalIgnoreCase);
var seconds = 2.0;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--seconds" && double.TryParse(args[i + 1], out var parsed))
    {
        seconds = parsed;
    }
}

using var engine = new FanOutEngine();
engine.RefreshDevices();

Console.WriteLine($"Render endpoints: {engine.Devices.Count}");
Console.WriteLine($"Default source: {engine.Devices.FirstOrDefault(d => d.Id == engine.DefaultDeviceId)?.Name ?? "(none)"}");
Console.WriteLine();

for (var i = 0; i < engine.Devices.Count; i++)
{
    var device = engine.Devices[i];
    var marker = device.Id == engine.DefaultDeviceId ? "*" : " ";
    Console.WriteLine($" {marker} [{i}] {device.Name}");
    Console.WriteLine($"      {device.KindLabel} · {device.SpecLabel} · {(device.IsFloat ? "float" : "pcm")} · {device.Id}");
}

var source = engine.Devices.FirstOrDefault(d => d.Id == engine.DefaultDeviceId) ?? engine.Devices.FirstOrDefault();
if (source is null)
{
    Console.WriteLine("FAIL: no render devices");
    return 1;
}

Console.WriteLine();
Console.WriteLine($"Starting capture from: {source.Name}");

using var pumpEnumerator = new MMDeviceEnumerator();
using var pumpDevice = pumpEnumerator.GetDevice(source.Id);
var wasMuted = pumpDevice.AudioEndpointVolume.Mute;
WasapiOut? pump = null;

if (!idle)
{
    pumpDevice.AudioEndpointVolume.Mute = true;

    var tone = new SignalGenerator(pumpDevice.AudioClient.MixFormat.SampleRate, 2)
    {
        Frequency = 440,
        Gain = 0.5,
        Type = SignalGeneratorType.Sin
    };

    pump = new WasapiOut(pumpDevice, AudioClientShareMode.Shared, false, 60);
    pump.Init(tone.Take(TimeSpan.FromSeconds(seconds + 2)).ToWaveProvider());
    pump.Play();
}

engine.Start(source.Id);

if (!silent)
{
    foreach (var device in engine.Devices)
    {
        if (string.Equals(device.Id, source.Id, StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        engine.SetSinkEnabled(device.Id, true);
        engine.SetSinkMuted(device.Id, !audible);
        engine.SetSinkVolume(device.Id, audible ? 0.04f : 0f);
        Console.WriteLine($"  sink enabled ({(audible ? "audible, 4% volume" : "muted")}): {device.Name}");
    }
}

var deadline = DateTime.UtcNow.AddSeconds(seconds);
var maxCapturePeak = 0f;
var nextTrace = DateTime.UtcNow;
while (DateTime.UtcNow < deadline)
{
    Thread.Sleep(100);
    var stats = engine.GetEngineStats();
    maxCapturePeak = Math.Max(maxCapturePeak, stats.CapturePeak);

    if (trace && DateTime.UtcNow >= nextTrace)
    {
        nextTrace = DateTime.UtcNow.AddMilliseconds(500);
        var sinkLine = string.Join(" | ", engine.Devices
            .Where(d => engine.SinkEnabled(d.Id))
            .Select(d =>
            {
                var s = engine.GetSinkStats(d.Id);
                return $"{s.BufferMs:0.0} ms {s.RatePpm:+0;-0;0} ppm ur={s.Underruns} push={s.PushedFrames} play={s.PlayedFrames}";
            }));
        Console.WriteLine($"  t={seconds - (deadline - DateTime.UtcNow).TotalSeconds:0.0}s capture={stats.CapturePeak:0.000} {sinkLine}");
    }
}

var final = engine.GetEngineStats();
Console.WriteLine();
Console.WriteLine($"Capture: {(final.IsRunning ? "running" : "stopped")} · {final.SampleRate} Hz · {final.Channels} ch · peak {maxCapturePeak:0.000} · active sinks {final.ActiveSinks}");

var failures = 0;
foreach (var device in engine.Devices)
{
    if (string.Equals(device.Id, source.Id, StringComparison.OrdinalIgnoreCase))
    {
        continue;
    }

    var sink = engine.GetSinkStats(device.Id);
    if (!sink.Enabled)
    {
        continue;
    }

    Console.WriteLine($"  sink {device.Name}: {sink.State} · buffer {sink.BufferMs:0.0} ms · underruns {sink.Underruns} · trim {sink.RatePpm:+0;-0;0} ppm · peak {sink.Peak:0.0000}{(sink.Error is null ? "" : " · " + sink.Error)}");
    if (sink.State == SinkState.Error)
    {
        failures++;
    }
}

engine.Stop();
if (pump is not null)
{
    pump.Stop();
    pump.Dispose();
}
pumpDevice.AudioEndpointVolume.Mute = wasMuted;
Console.WriteLine();
Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures} sink errors)");
return failures == 0 ? 0 : 1;
