using SoundShare.Engine.Network;

// Usage: SoundShare.Client.exe [ws://192.168.1.42:48200/ws] [--password secret] [--all-bt] [--latency 40]
string target = string.Empty;
string? password = null;
var allBluetooth = false;
var latencyMs = RelayClient.DefaultTargetBufferMs;

for (var i = 0; i < args.Length; i++)
{
    if ((args[i].Equals("--password", StringComparison.OrdinalIgnoreCase) ||
         args[i].Equals("--pin", StringComparison.OrdinalIgnoreCase)) &&
        i + 1 < args.Length)
    {
        password = args[++i];
    }
    else if (args[i].Equals("--latency", StringComparison.OrdinalIgnoreCase) &&
             i + 1 < args.Length &&
             int.TryParse(args[++i], out var parsedLatency))
    {
        latencyMs = Math.Clamp(parsedLatency, RelayClient.MinTargetBufferMs, RelayClient.MaxTargetBufferMs);
    }
    else if (args[i].Equals("--all-bt", StringComparison.OrdinalIgnoreCase))
    {
        allBluetooth = true;
    }
    else if (!args[i].StartsWith("--", StringComparison.Ordinal) && string.IsNullOrEmpty(target))
    {
        target = args[i];
    }
}

if (string.IsNullOrWhiteSpace(target))
{
    Console.Write("Host relay IP or URL (e.g. 192.168.1.42 or ws://192.168.1.42:48200/ws): ");
    target = Console.ReadLine()?.Trim() ?? string.Empty;
}

if (string.IsNullOrWhiteSpace(target))
{
    Console.WriteLine("No relay URL supplied. Exiting.");
    return 1;
}

if (string.IsNullOrWhiteSpace(password))
{
    Console.Write("Server password: ");
    password = ReadMaskedPassword();
}

if (string.IsNullOrWhiteSpace(password))
{
    Console.WriteLine("Password is required to connect to the SoundShare relay server.");
    return 1;
}

string normalizedUrl;
try
{
    normalizedUrl = RelayClient.NormalizeWebSocketUrl(target);
}
catch (Exception ex)
{
    Console.WriteLine($"[ERROR] {ex.Message}");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

Console.WriteLine($"SoundShare Relay Client -> {normalizedUrl}");
Console.WriteLine(allBluetooth
    ? "Mode: play to up to 4 local Bluetooth outputs on this client PC."
    : "Mode: play to this PC's default audio output.");

using var client = new RelayClient();
Console.WriteLine($"Target buffer: {latencyMs} ms (event-driven WASAPI shared mode)");
client.Start(normalizedUrl, RelayServer.DefaultPort, password, allBluetooth, latencyMs);

var lastStatus = string.Empty;
var lastReportedPackets = 0L;
var exitCode = 0;

try
{
    while (!cts.IsCancellationRequested)
    {
        var stats = client.GetStats();
        if (!string.Equals(stats.StatusText, lastStatus, StringComparison.Ordinal))
        {
            lastStatus = stats.StatusText;
            Console.WriteLine($"[INFO] {stats.StatusText}");
        }

        if (stats.Connected && stats.PacketsReceived - lastReportedPackets >= 256)
        {
            lastReportedPackets = stats.PacketsReceived;
            var delay = stats.EstimatedDelayMs is double delayMs ? $" · est. relay delay {delayMs:0} ms" : string.Empty;
            var buffer = stats.PlaybackBufferMs is double bufferMs ? $" · playback buffer {bufferMs:0} ms" : string.Empty;
            Console.WriteLine($"[LIVE] {stats.PacketsReceived} packets · {stats.SampleRate} Hz · {stats.Channels} ch · {stats.ActiveOutputs} output(s){delay}{buffer}");
        }

        if (!client.IsRunning && !stats.Connected && stats.Error is not null)
        {
            if (stats.Error.Contains("429", StringComparison.Ordinal) ||
                stats.Error.Contains("Locked out", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[ERROR] Too many failed password attempts. Wait 30 seconds and try again.");
                exitCode = 3;
            }
            else
            {
                Console.WriteLine($"[ERROR] {stats.Error}");
                exitCode = 2;
            }
            break;
        }

        await Task.Delay(250, cts.Token);
    }
}
catch (OperationCanceledException)
{
}

client.Stop();
if (exitCode == 0)
{
    Console.WriteLine("Stopped cleanly.");
}
return exitCode;

static string ReadMaskedPassword()
{
    var chars = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return new string(chars.ToArray());
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (chars.Count > 0)
            {
                chars.RemoveAt(chars.Count - 1);
                Console.Write("\b \b");
            }
            continue;
        }
        if (!char.IsControl(key.KeyChar))
        {
            chars.Add(key.KeyChar);
            Console.Write('*');
        }
    }
}
