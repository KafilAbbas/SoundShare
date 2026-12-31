# SoundShare Listener (Android Phone & Tablet)

Native Kotlin + Jetpack Compose + Material 3 companion app for **SoundShare**.
Connects to your Windows PC's password-protected **Wi-Fi Relay Server** (`POST /auth` → single-use `?token=` WebSocket) and streams live `SSAR` v1 audio with per-device tuning.

## Features
- **Adaptive phone & tablet layout:** single-column scroll on phones, side-by-side two-pane studio console on tablets/foldables/landscape (`>= 700.dp`).
- **Password-protected connection:** supports IP, `IP:port`, `http://`, `https://`, `ws://`, and `wss://`. Password is masked with Show/Hide, held only in memory, and never saved to disk or placed in WebSocket URLs.
- **Personal Audio Tuning (this device only):** Flat / Music / Movie / Game / Night / Custom presets, Volume (0–150%), 3-band RBJ EQ (Bass 100 Hz, Dialogue 2.2 kHz, Treble 8 kHz), Mid-Side Stereo Width (0–200%), Night Mode dynamics compressor, Sync/Jitter buffer (40–450 ms), Mute, and Reset. Saved locally via DataStore.
- **Background playback:** foreground `mediaPlayback` service with notification status + Disconnect button, audio focus handling, Wi-Fi low-latency lock, and headphone-unplug pause (`ACTION_AUDIO_BECOMING_NOISY`).

## Build & Run
1. Install **Android Studio** (Koala / Ladybug or newer) with Android SDK 35 and JDK 17.
2. Open the `android/` folder in Android Studio.
3. Let Gradle sync, then run on a phone/tablet emulator or physical device on the **same Wi-Fi network** as your SoundShare Windows PC.
4. From CLI (once Android SDK + Gradle are installed):
   ```powershell
   gradle :app:testDebugUnitTest
   gradle :app:assembleDebug
   ```
   (Android Studio can also generate `gradlew` automatically via `gradle wrapper`.)

## Notes
- Plain `http://` / `ws://` is restricted to private/local hosts (`192.168.x.x`, `10.x.x.x`, `172.16–31.x.x`, `localhost`, `*.local`, or single-label LAN hostnames). Public domains require `https://` / `wss://`.
- Apple/iOS/macOS is intentionally deferred.
