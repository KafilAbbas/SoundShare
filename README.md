# SoundShare

One audio stream, every speaker. SoundShare captures system audio from any playback device and fans it out to as many other outputs as you want — wired headphones, Bluetooth headphones, speakers, HDMI, USB — with per-output volume, delay and automatic clock-drift correction so everything lands together.

![SoundShare](docs/screenshot.png)

> **Status:** `v0.1` Windows desktop. Android client and virtual-audio-device work are on the [roadmap](#roadmap).

## Why it exists

Windows plays to exactly one default output at a time. SoundShare takes the audio that is already playing on a chosen device (WASAPI loopback, no driver, no virtual cable), copies it into a ring buffer per output, and feeds each output through its own render stream.

- **Any output, any mix** — Bluetooth + wired + USB + HDMI at the same time.
- **Virtual speaker (optional driver)** — install the bundled driver and *SoundShare Virtual Audio* appears in Windows' output list. One click sets it as the default output and captures from it, so every app routes through SoundShare without changing its audio settings.
- **Follow Windows default** — the capture source tracks whatever Windows is currently playing to.
- **Delay alignment** — Bluetooth adds 100–300 ms. Leave the slow headphones at `0 ms`, add delay to the faster outputs until they line up.
- **Auto-tune** — plays a short sweep through each armed output, records it with your microphone, and sets every delay automatically so the outputs land together.
- **Click sync** — replaces the audio with a 2 Hz click on every output so you can align them by ear when the microphone cannot hear a quiet device.
- **Silence source while sharing** — mutes the capture device output; loopback capture keeps running, so you hear only the armed outputs (no double audio from FxSound or the laptop speakers).
- **Drift correction** — every sound card runs on its own crystal (20–200 ppm). Each sink resamples by up to ±1% to keep its buffer locked at the configured target, so long sessions never drift or click.
- **Hot plug** — devices appearing/disappearing are picked up automatically; settings are remembered per device.
- **Real volume control** — the per-output slider drives that device's Windows endpoint volume, so 100% is the device's full output instead of being capped by whatever Windows had set. The previous volume is restored when sharing stops.
- **Safe by default** — the source device keeps playing normally unless you enable *Silence source while sharing*; the previous mute state is restored on stop.

| | |
|---|---|
| Latency added per output | ~100 ms (80 ms target ring + 20 ms WASAPI buffer) |
| Clock trim range | ±1% (±10 000 ppm), displayed live |
| Max user delay | 500 ms per output, 1 ms steps |
| Volume | 0–150% per output: 0–100% sets the Windows device volume, 100–150% adds digital boost with soft limiting |
| Sample rates | Any source/sink combination — resampling is handled per sink |
| Virtual endpoint | `SoundShare Virtual Audio` (optional, kernel driver) |

## Run it

The repo ships with a project-local .NET 8 SDK in `.dotnet/` (git-ignored, no admin install needed).

```powershell
# build + launch
.\scripts\run.ps1

# or directly
.\.dotnet\dotnet.exe run --project .\src\SoundShare.App\SoundShare.App.csproj
```

1. Pick the **capture source** — the device Windows is currently playing to.
2. Arm the **outputs** you want (toggle on the right of each card).
3. Press **Start sharing**.
4. If two outputs sound out of step, raise **Delay** on the one that sounds *early* (usually the wired one).

### Virtual speaker mode (recommended once the driver is installed)

The **VIRTUAL OUTPUT** panel in the left rail shows the state of the virtual endpoint:

| Badge | Meaning | Action |
|---|---|---|
| `DRIVER READY` | `SoundShare Virtual Audio` is installed | **Use & set as default** — makes it the Windows default output (console/multimedia/communications), switches capture to it, restarts fan-out |
| `COMPATIBLE DEVICE` | A third-party virtual endpoint was found (VB-CABLE, VoiceMeeter, Scream) | same button, using that device |
| `NOT INSTALLED` | no virtual endpoint | **Driver setup** opens `driver/` with build/install instructions |

After that, apps play into the virtual speaker and SoundShare delivers the audio to every armed
output. Nothing else needs to be reconfigured per app. See [`driver/README.md`](driver/README.md)
for the build/sign/install steps and their requirements (WDK, administrator, Secure Boot/test
signing or an EV certificate).

Without the driver the app still works: it captures the default output device directly. Turning on
**Follow Windows default** makes that automatic when the user switches outputs, and **Silence source
while sharing** mutes that device so nothing leaks out of the laptop speakers.

The panel only lists real virtual *sinks* (SoundShare driver, Scream, VB-CABLE, VoiceMeeter).
FxSound is an enhancer that always renders to a physical device, so it is not offered as a virtual
output — use *Silence source while sharing* with FxSound as the capture source instead.

### Auto-tune (automatic delay alignment)

![Auto-tune](docs/auto-tune.png)

Press **Auto-tune** in the Outputs header. SoundShare then, for each armed output:

1. plays a 350 ms logarithmic sweep (300 → 3500 Hz) through that output only,
2. records it with the selected microphone,
3. decimates the recording to 8 kHz and runs a normalized cross-correlation against the reference
   sweep to find the arrival sample,
4. repeats up to three times if the signal is too weak or ambiguous.

Once every output has a measurement, the slowest one is left at `0 ms` and the others receive
`slowest − measured` (clamped to 0–500 ms). **Apply** writes those delays into the running sinks.

Each output is measured **three times**. The samples are clustered (within 80 ms) and the median of
the largest cluster is used, so one bad sweep cannot skew the result. If the samples disagree, the
output is marked **Unstable** and excluded from the delay calculation rather than applying a wrong
number — retry with the device closer to the microphone.

Notes:

- Measurements are **relative**, so the microphone's own capture latency cancels out. The absolute
  numbers include the mic path and are not the device's datasheet latency.
- The sweep is audible. Turn the volume up and keep the room quiet; for headphones, hold them near
  the microphone during the sweep.
- Auto-tune stops the fan-out while it measures (to avoid feeding the test tone back into the
  outputs) and restarts it afterwards if it was running.
- If an output fails, the others still get aligned; re-run to retry just the failures. Delays are
  ordinary per-device settings, so you can always nudge them by hand afterwards.

Headless equivalent for diagnostics:

```powershell
.\scripts\selftest.ps1 -Measure     # prints measured latency per output and the suggested delays
```

#### Tuning quiet earbuds

Small earbuds are the hard case: the microphone barely hears them, and their latency changes with
codec and connection. What works, in order:

1. **Let auto-tune boost the volume.** While measuring, SoundShare sets the output endpoint volume
   to 100% and restores your setting afterwards. If your earbuds were at 30%, this alone often
   fixes the "signal too quiet" failure.
2. **Cup the earbud around the microphone.** Hold one earbud directly against the laptop mic
   (or inside a cupped hand over it) during its sweep. Do one earbud at a time.
3. **Keep them out of a call.** If any app is using the earbud microphone, Windows switches the
   earbuds to the Hands-Free profile, which has completely different latency. Close calls/meetings
   first, then re-run auto-tune.
4. **If the mic still cannot hear them, use Click sync.** Arm the outputs, press **Start sharing**,
   then enable **Click sync** in the Outputs header. Every output now plays a 2 Hz click instead of
   the captured audio. Put one earbud in each ear (e.g. earbuds left, wired right) and raise the
   **Delay** slider on the output that clicks *early* until the two clicks fuse into one. Turn Click
   sync off when done — your delays stay.
5. **Re-tune after reconnecting.** Bluetooth latency is negotiated per connection; a fresh pairing
   or a codec change can shift it by tens of milliseconds. Re-running auto-tune (or a quick
   click-sync check) takes seconds.

Click sync is also the fastest sanity check for any setup: if the clicks sound like a flam rather
than a single tick, the delays are wrong; if they fuse, the outputs are aligned.

#### Manual mode (one output at a time)

Flip **Manual per-output microphones** in the Auto-tune dialog. Every output then gets its own
microphone picker and a **Measure** button:

1. Pick the output and the microphone that hears it best. SoundShare pre-selects the matching
   headset mic when it can (*Headphones (Redmi Buds 5C)* → *Headset (Redmi Buds 5C)*).
2. Hold that earbud against the mic and press **Measure**.
3. Repeat for the other outputs. **Apply** unlocks once two stable measurements exist.

It is the same measurement as automatic mode, just driven one output at a time, so you can position
the microphone per device instead of compromising on one spot for everything. Delays are computed
from whichever outputs you measured.

## How it works

```
source endpoint (WASAPI loopback, float32)
        │  capture thread + 10 ms keep-alive clock
        ▼
┌──────────────────────────────────────────────────────┐
│ FanOutEngine                                         │
│   capture PCM ──► channel-map ──► push into each     │
│                                   sink ring buffer   │
└───────────────┬──────────────────┬───────────────────┘
                ▼                  ▼
        SinkPipeline A      SinkPipeline B        …
        ┌──────────────────────────────────────┐
        │ ring buffer @ source rate            │
        │ read pointer steps sourceRate/       │
        │ sinkRate × (1 + trim)                │
        │ Catmull-Rom interpolation            │
        │ occupancy controller → ±trim         │
        │ gain, mute, soft limit → IWaveProvider│
        └──────────────┬───────────────────────┘
                       ▼
              WasapiOut → endpoint
```

- **Fan-out** (`src/SoundShare.Engine/Audio/FanOutEngine.cs`) — owns the loopback capture, the per-device configuration (`Enabled`, `Volume`, `DelayMs`, `Muted`), the keep-alive clock that feeds silence when the source is idle, and hot-plug notifications.
- **Sink** (`src/SoundShare.Engine/Audio/SinkPipeline.cs`) — a single output: ring buffer sized for 500 ms delay + slack, fractional-rate reader with Catmull-Rom interpolation, PI-style occupancy controller that trims playback rate to hold `80 ms + userDelay`, volume/mute/soft-limit, and per-sink telemetry.
- **Delay** — changing delay does not re-encode anything: increasing it appends silence at the write side, decreasing it advances the read side. Instant, no pitch change, 1 ms resolution.
- **Drift** — `occupancy` is measured on every read; `trim` integrates the normalized error and clamps to ±1%. At 48 kHz that is enough for real consumer hardware and it stays inaudible.
- **Virtual endpoint** (`driver/`) — a WaveRT render-only miniport that gives Windows a real *SoundShare Virtual Audio* speaker. The app captures its loopback exactly like any other device, so there is no second audio path to maintain. Default-device switching uses the `IPolicyConfig` COM interface (the same undocumented API SoundSwitch/EarTrumpet use).
- **Silence source** — muting a WASAPI endpoint does not stop loopback capture (verified), so the app mutes the source device while still reading its stream, then restores the previous mute state on stop.
- **Auto-tune** (`LatencyMeasurer`) — renders a log sweep through one device, records the microphone, decimates to 8 kHz, and finds the arrival sample by normalized cross-correlation (energy-prefix normalization, so loudness doesn't bias the peak). Each output is measured three times; samples are clustered within 80 ms and the median of the largest cluster is used, with the spread reported. Delays are `slowest − measured`, clamped to 0–500 ms.

### Design choices taken from the research

- **WaveSync** (MIT) — loopback + per-sink render streams with a dedicated ring buffer and delay shaping is the architecture used here.
- **MultiAudioOutput** (MIT) — adaptive drift correction and the telemetry-first UI.
- **AudioMesh** — the insight that clock drift, not latency, is what breaks long multi-output sessions.
- **Synchronous Audio Router / Scream / Microsoft `sysvad`** — the path to a real kernel/virtual endpoint (see roadmap).

## Project layout

```
src/SoundShare.Engine/      audio engine (net8.0-windows, NAudio)
  Audio/FanOutEngine.cs       capture, fan-out, keep-alive, hot-plug, config
  Audio/SinkPipeline.cs       ring buffer, resampler, drift controller, reader
  Audio/AudioDeviceCatalog.cs endpoint enumeration + classification
  Audio/DeviceWatcher.cs      IMMNotificationClient wrapper
  Audio/PcmConvert.cs         float32 <-> PCM16/24/32 conversion
  Models/                     endpoint info + telemetry records
src/SoundShare.App/         WPF shell (net8.0-windows)
  Themes/Theme.xaml           colors, typography, control templates
  Controls/                   KindIcon, LevelMeter (custom drawn)
  ViewModels/                 MainViewModel, DeviceViewModel
  Services/AppSettings.cs     JSON persistence
tools/SoundShare.SelfTest/  headless end-to-end audio test
driver/                     virtual audio endpoint (Scream-derived, MS-PL)
  README.md                   build/sign/install guide and requirements
  SCREAM-LICENSE.txt          upstream license (attribution required)
scripts/                    run.ps1, selftest.ps1, fetch/build/install/uninstall-driver.ps1
```

Dev switches on the app: `--demo` arms every output muted and starts, `--screenshot <file>` renders the window to a PNG and exits, `--screenshot-tune <file>` renders the auto-tune dialog, `--check-default <file>` verifies the default-device COM path without changing anything.

## Known limits

- **Auto-tune needs a microphone.** It measures relative arrival times; outputs that are inaudible to the mic (e.g. headphones on the other side of the room) will fail and be reported as such. Use **Click sync** for those.
- **Bluetooth latency is not constant.** It depends on codec, connection and whether the headset is in a call (HFP). Re-tune after reconnecting.
- **Relative sync, not absolute low latency.** Every output carries a ~100 ms ring. That is what absorbs Bluetooth jitter and lets wired outputs be delayed to match wireless ones. A "low latency" preset is planned.
- **Bluetooth radios.** One A2DP stream per radio/adapter. Two Bluetooth headsets usually need two adapters (or LE Audio, which is the real answer — see roadmap).
- **WASAPI loopback only.** DRM-protected streams (some Netflix/Spotify paths) may not be captured; that is a Windows rule, not a bug.
- **Shared-mode rendering.** Exclusive-mode applications are not mixed into the source endpoint.
- **Windows only for now.** The engine is deliberately isolated so an Android/network receiver can feed from it.

## Roadmap

| Version | Goal |
|---|---|
| v0.2 | Virtual audio endpoint — *SoundShare Virtual Audio* driver, one-click set-as-default, follow-Windows-default. **Done** (driver build/install requires WDK + admin, see `driver/README.md`). |
| v0.3 | Android receiver app (Oboe) + Opus/UDP streaming, Snapcast-compatible clock sync — one PC, many phones, each on its own headphones. |
| v0.4 | Per-app capture via process loopback, so individual apps can be routed without changing the system default. |
| v0.5 | LE Audio / Auracast hand-off when the adapter and earbuds support it (true 1→many wireless, ~20–50 ms), using the native Windows *Shared audio* stack where available. |
| v0.6 | Per-output EQ, presets/profiles, tray mode, low-latency mode (smaller ring for wired-only setups). |

## Credits & license

SoundShare is MIT-licensed (see `LICENSE`). Audio I/O is built on [NAudio](https://github.com/naudio/NAudio) (MIT). The virtual audio endpoint derives from [Scream](https://github.com/duncanthrax/scream) by Tom Kistner, licensed MS-PL — see `driver/SCREAM-LICENSE.txt`; the upstream kernel miniport is kept intact and only rebranded. Architectural inspiration: [WaveSync](https://github.com/Indal-Singh/WaveSync), [MultiAudioOutput](https://github.com/VivxKumar07/MultiAudioOutput), [AudioMesh](https://github.com/issacjohn/AudioMesh), [Synchronous Audio Router](https://github.com/eiz/SynchronousAudioRouter).
#   S o u n d S h a r e  
 