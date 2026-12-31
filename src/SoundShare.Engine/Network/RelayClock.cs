using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoundShare.Engine.Network;

internal sealed class RelayClock
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private sealed record Sample(double OffsetMs, double ReceivedAtMs);

    private Sample? _sample;

    public static double NowMs => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

    public async Task SynchronizeAsync(Uri healthUri, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try
                {
                    var sentAtMs = NowMs;
                    var health = await Http.GetFromJsonAsync<JsonElement>(healthUri, token).ConfigureAwait(false);
                    var receivedAtMs = NowMs;
                    if (health.ValueKind == JsonValueKind.Object && health.TryGetProperty("clockUs", out var clock) &&
                        clock.ValueKind == JsonValueKind.Number && clock.TryGetUInt64(out var clockUs))
                    {
                        RecordSample(clockUs, sentAtMs, receivedAtMs);
                    }
                }
                catch (HttpRequestException) { }
                catch (JsonException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void RecordSample(ulong serverClockUs, double sentAtMs, double receivedAtMs)
    {
        var roundTripMs = receivedAtMs - sentAtMs;
        if (roundTripMs is < 0 or > 250)
        {
            return;
        }

        var midpointMs = sentAtMs + roundTripMs / 2;
        Volatile.Write(ref _sample, new Sample(serverClockUs / 1000.0 - midpointMs, receivedAtMs));
    }

    public double? EstimateDelayMs(ulong audioTimestampUs, double queuedAtMs, double playbackBufferMs)
    {
        var sample = Volatile.Read(ref _sample);
        if (sample is null || Math.Abs(queuedAtMs - sample.ReceivedAtMs) > 10_000)
        {
            return null;
        }

        return Math.Max(0, queuedAtMs + sample.OffsetMs - audioTimestampUs / 1000.0 + playbackBufferMs);
    }
}
