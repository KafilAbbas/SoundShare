# Multi-Channel (5.1 / 7.1 / 7.1.2) Input Setup

SoundShare's `BedRouter` automatically detects any capture endpoint delivering **6+ channels** (`WAVEFORMATEXTENSIBLE` standard order: `FL, FR, FC, LFE, BL, BR, SL, SR, TFL, TFR`) and routes **discrete channels** directly to each output's assigned `OutputRole`:

| Source Bed | `Front` | `Center` | `Sub` | `Surround` | `Height` | `Mirror` / `Binaural 3D` |
|---|---|---|---|---|---|---|
| **5.1** (6 ch) | FL / FR | FC (discrete) | LFE (discrete) | SL / SR (discrete) | SL/SR ambient fallback | ITU-R BS.775 stereo downmix |
| **7.1** (8 ch) | FL / FR | FC (discrete) | LFE (discrete) | SL+BL / SR+BR | SL/SR ambient fallback | ITU-R BS.775 stereo downmix |
| **7.1.2** (10 ch) | FL / FR | FC (discrete) | LFE (discrete) | SL+BL / SR+BR | TFL / TFR (discrete) | ITU-R BS.775 stereo downmix |

## Option A — No Driver Signing Required (Fastest)
Install **VoiceMeeter Banana/Potato** or configure **VB-Cable** in Windows Sound Control Panel (`mmsys.cpl`) -> **Playback** -> **Configure Speakers** -> choose **5.1 Surround** or **7.1 Surround** at **48 kHz**. Point Windows at that virtual endpoint and select it as SoundShare's capture source.

## Option B — SoundShare Virtual Audio (WDK Driver)
The bundled Scream-derived driver (`scripts/fetch-driver.ps1` + `scripts/build-driver.ps1`) defaults to 2-channel WaveRT PCM to stay conservative and signed. To expose native **6-channel (5.1)** or **8-channel (7.1)** formats on your own signed build, widen the pin format range (`MaxChannels`) in the Scream miniport wave descriptor inside `driver/build/SoundShareAudio/` before running `scripts/build-driver.ps1`, then rebuild and sign with WDK + EV cert (or test signing).

## Wireless Node Streaming (UDP)
SoundShare can stream live low-latency **PCM16 over UDP** (protocol magic `"SSAR"`, version `1`, 24-byte little-endian header, MTU-safe `<= 1400` bytes/packet, default port `48100`) to any companion receiver node on your LAN (phone, Raspberry Pi, or secondary PC) acting as a wireless surround/height speaker.
