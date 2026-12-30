using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;

var silent = args.Contains("--silent", StringComparer.OrdinalIgnoreCase);
var idle = args.Contains("--idle", StringComparer.OrdinalIgnoreCase);
var click = args.Contains("--click", StringComparer.OrdinalIgnoreCase);
var muteSource = args.Contains("--mute-source", StringComparer.OrdinalIgnoreCase);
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

if (args.Contains("--boost-test", StringComparer.OrdinalIgnoreCase))
{
    var sourceDevice = engine.Devices.FirstOrDefault(d => d.Id == engine.DefaultDeviceId) ?? engine.Devices.FirstOrDefault();
    var sinkDevice = engine.Devices.FirstOrDefault(d => d.Id != sourceDevice?.Id);
    if (sourceDevice is null || sinkDevice is null)
    {
        Console.WriteLine("FAIL: need at least two render devices");
        return 1;
    }

    using var boostEnumerator = new MMDeviceEnumerator();
    using var boostSource = boostEnumerator.GetDevice(sourceDevice.Id);
    using var boostSink = boostEnumerator.GetDevice(sinkDevice.Id);

    var tone = new SignalGenerator(boostSource.AudioClient.MixFormat.SampleRate, 2)
    {
        Frequency = 440,
        Gain = 0.5,
        Type = SignalGeneratorType.Sin
    };

    boostSource.AudioEndpointVolume.Mute = true;
    boostSink.AudioEndpointVolume.Mute = true;

    var boostPump = new WasapiOut(boostSource, AudioClientShareMode.Shared, false, 60);
    boostPump.Init(tone.Take(TimeSpan.FromSeconds(4)).ToWaveProvider());
    boostPump.Play();

    engine.Start(sourceDevice.Id);
    engine.SetSinkEnabled(sinkDevice.Id, true);
    engine.SetSinkVolume(sinkDevice.Id, 1.5f);
    Thread.Sleep(2500);

    var stats = engine.GetSinkStats(sinkDevice.Id);
    var endpoint = boostSink.AudioEndpointVolume.MasterVolumeLevelScalar;

    engine.Stop();
    boostPump.Stop();
    boostPump.Dispose();
    boostSource.AudioEndpointVolume.Mute = false;
    boostSink.AudioEndpointVolume.Mute = false;

    var ok = stats.Peak > 0.6f && Math.Abs(endpoint - 1.0) < 0.03;
    Console.WriteLine($"sinkPeak={stats.Peak:0.000} endpoint={endpoint:0.00} (expected peak ~0.75, endpoint 1.00)");
    Console.WriteLine(ok ? "PASS" : "FAIL");
    return ok ? 0 : 1;
}

if (args.Contains("--volume-map", StringComparer.OrdinalIgnoreCase))
{
    var sourceDevice = engine.Devices.FirstOrDefault(d => d.Id == engine.DefaultDeviceId) ?? engine.Devices.FirstOrDefault();
    var sinkDevice = engine.Devices.FirstOrDefault(d => d.Id != sourceDevice?.Id);
    if (sourceDevice is null || sinkDevice is null)
    {
        Console.WriteLine("FAIL: need at least two render devices");
        return 1;
    }

    using var mapEnumerator = new MMDeviceEnumerator();
    using var mapDevice = mapEnumerator.GetDevice(sinkDevice.Id);
    var original = mapDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

    engine.Start(sourceDevice.Id);
    engine.SetSinkEnabled(sinkDevice.Id, true);
    engine.SetSinkVolume(sinkDevice.Id, 1.5f);
    Thread.Sleep(400);
    var at150 = mapDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

    engine.SetSinkVolume(sinkDevice.Id, 0.4f);
    Thread.Sleep(400);
    var at40 = mapDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

    engine.Stop();
    Thread.Sleep(400);
    var restored = mapDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

    var ok = Math.Abs(at150 - original) < 0.03 && Math.Abs(at40 - original) < 0.03 && Math.Abs(restored - original) < 0.03;
    Console.WriteLine($"softwareGainOnly: original={original:0.00} at150={at150:0.00} at40={at40:0.00} restored={restored:0.00}");
    Console.WriteLine(ok ? "PASS" : "FAIL");
    return ok ? 0 : 1;
}

if (args.Contains("--volume-test", StringComparer.OrdinalIgnoreCase))
{
    var sourceDevice = engine.Devices.FirstOrDefault(d => d.Id == engine.DefaultDeviceId) ?? engine.Devices.FirstOrDefault();
    if (sourceDevice is null)
    {
        Console.WriteLine("FAIL: no render device");
        return 1;
    }

    var events = 0;
    engine.DevicesChanged += (_, _) => Interlocked.Increment(ref events);
    engine.Start(sourceDevice.Id);
    Thread.Sleep(400);

    using var volumeEnumerator = new MMDeviceEnumerator();
    using var volumeDevice = volumeEnumerator.GetDevice(sourceDevice.Id);
    var original = volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

    for (var i = 0; i < 6; i++)
    {
        volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = i % 2 == 0 ? 0.35f : 0.55f;
        Thread.Sleep(120);
    }

    volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = original;
    Thread.Sleep(700);

    var stillRunning = engine.IsRunning;
    engine.Stop();

    Console.WriteLine($"volumeChanges=6 devicesChangedEvents={events} stillRunning={stillRunning}");
    Console.WriteLine(events == 0 && stillRunning ? "PASS" : "FAIL");
    return events == 0 && stillRunning ? 0 : 1;
}

if (args.Contains("--measure", StringComparer.OrdinalIgnoreCase))
{
    var inputs = AudioDeviceCatalog.EnumerateCaptureDevices(out var defaultInput);
    var input = inputs.FirstOrDefault(i => i.Id == defaultInput) ?? inputs.FirstOrDefault();
    if (input is null)
    {
        Console.WriteLine("FAIL: no capture device (microphone) found");
        return 1;
    }

    Console.WriteLine($"Microphone: {input.Name} ({input.SpecLabel})");
    Console.WriteLine();

    var measurer = new LatencyMeasurer();
    var results = new List<(string Name, LatencyMeasurement Result)>();

    foreach (var device in engine.Devices)
    {
        Console.Write($"Measuring {device.Name} ... ");
        var result = await measurer.MeasureAsync(device.Id, input.Id, CancellationToken.None);
        results.Add((device.Name, result));
        Console.WriteLine(result.Success
            ? $"OK  latency={result.LatencyMs:0.0} ms  spread={result.SpreadMs:0.0}  n={result.Samples}  stable={result.Stable}  confidence={result.Confidence:0.00}"
            : $"FAIL  {result.Error}  (latency={result.LatencyMs:0.0} ms, level={result.Level:0.0000})");
    }

    var measured = results.Where(r => r.Result.Success && r.Result.Stable).ToList();
    if (measured.Count >= 2)
    {
        var slowest = measured.Max(r => r.Result.LatencyMs);
        Console.WriteLine();
        Console.WriteLine("Suggested delays:");
        foreach (var (name, result) in measured)
        {
            var delay = (int)Math.Round(Math.Clamp(slowest - result.LatencyMs, 0, 500));
            Console.WriteLine($"  {name}: {delay} ms");
        }
    }

    return 0;
}

if (args.Contains("--latency", StringComparer.OrdinalIgnoreCase))
{
    using var latencyEnumerator = new MMDeviceEnumerator();
    foreach (var device in latencyEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
    {
        var client = device.AudioClient;
        try
        {
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 0, 0, client.MixFormat, Guid.Empty);
            Console.WriteLine($"{device.FriendlyName}");
            Console.WriteLine($"   streamLatency={client.StreamLatency / 10000.0:0.0} ms  buffer={client.BufferSize} frames  defaultPeriod={client.DefaultDevicePeriod / 10000.0:0.0} ms  minPeriod={client.MinimumDevicePeriod / 10000.0:0.0} ms");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{device.FriendlyName}: probe failed: {ex.Message}");
        }
        device.Dispose();
    }
    return 0;
}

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
    if (!muteSource)
    {
        pumpDevice.AudioEndpointVolume.Mute = true;
    }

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

engine.MuteSource = muteSource;
engine.Start(source.Id);

if (click)
{
    engine.SetClickSync(true);
    Console.WriteLine("  click sync enabled (2 Hz metronome replaces the captured audio)");
}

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
if (muteSource)
{
    Console.WriteLine($"Source endpoint muted during run: {pumpDevice.AudioEndpointVolume.Mute}");
}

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
if (muteSource)
{
    Console.WriteLine($"Source endpoint restored after stop: {!pumpDevice.AudioEndpointVolume.Mute}");
}
Console.WriteLine();
Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures} sink errors)");
return failures == 0 ? 0 : 1;
