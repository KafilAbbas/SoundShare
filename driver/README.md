# SoundShare Virtual Audio (driver)

This folder produces the Windows **virtual speaker** that gives SoundShare its own entry in the
sound output list, the same way FxSound / VB-Cable / VoiceMeeter do it.

Once installed and selected as the default output:

```
any app ──► "SoundShare Virtual Audio" (kernel render endpoint)
                    │  WASAPI loopback
                    ▼
            SoundShare fan-out  ──►  headphones, speaker, HDMI, USB …
```

The driver is a **render-only virtual audio endpoint**. It has no hardware behind it: audio that
apps send to it is consumed by SoundShare's existing loopback capture, then copied to every armed
output with delay + drift correction. No app-side changes are needed — the endpoint looks like any
other speaker to Windows.

## Two ways to get a virtual endpoint

**Fastest (no build, no admin test-signing):** install **VB-CABLE** (or VoiceMeeter) once. It is a
signed, ready-made virtual cable; SoundShare auto-detects `CABLE Input` in the VIRTUAL OUTPUT panel
and its **Use & set as default** button points Windows at it. Nothing to compile.

**Our own endpoint:** the Scream-derived driver in this folder, which gives a device literally named
*SoundShare Virtual Audio*. It is the same architecture as VB-CABLE, just branded and open source —
but it must be built with the WDK and signed (test signing or an EV certificate) before Windows will
load it.

Note: **FxSound is not a virtual sink.** It is an enhancer that always renders to a physical device,
so it cannot be used as the "silent" endpoint. SoundShare's *Silence source while sharing* toggle
covers that case without any driver: it mutes the capture device's own output while the loopback
capture keeps running.

## Why there is a driver at all

Windows has no user-mode API for creating an audio endpoint. Every "virtual speaker" product ships
a signed kernel driver (PortCls/WaveRT miniport). There is no supported shortcut.

This project therefore derives from **Scream** (`duncanthrax/scream`), a proven open-source WaveRT
virtual render driver, licensed **MS-PL** (see `SCREAM-LICENSE.txt`). We keep its engine intact and
only rebrand the endpoint, service and binary names. That is deliberately conservative: the risky
part of a virtual audio device is the kernel miniport, and we do not rewrite it.

## Requirements

| Step | Needs |
|---|---|
| `scripts/fetch-driver.ps1` | Git, network (downloads upstream source once) |
| `scripts/build-driver.ps1` | Visual Studio 2022 C++ tools **+ Windows Driver Kit (WDK)** |
| `scripts/install-driver.ps1` | **Administrator**, and either Secure Boot disabled (test signing) or an EV certificate |
| Running the app | nothing — it works without the driver by capturing the default output |

## Build

```powershell
.\scripts\fetch-driver.ps1          # clone upstream, copy, rebrand -> driver\build\SoundShareAudio
.\scripts\build-driver.ps1          # WDK build -> SoundShareAudio.sys
.\scripts\build-driver.ps1 -Platform arm64
```

Generated files live in `driver\build\` (git-ignored). Upstream sources live in `driver\upstream\`
(git-ignored). Nothing in this repo is a prebuilt binary.

## Install

```powershell
# Development machine: self-signed + test signing (Secure Boot must be OFF)
.\scripts\install-driver.ps1 -EnableTestSigning

# If test signing was just enabled, reboot before the device can start.
```

Production distribution requires signing through the Microsoft Hardware Dev Center (EV cert +
attestation signing); test signing is not suitable for end users because it lowers boot security.

## Uninstall

```powershell
.\scripts\uninstall-driver.ps1 -DisableTestSigning
```

## Using it from SoundShare

1. Install the driver, then start SoundShare.
2. The left panel's **VIRTUAL OUTPUT** badge turns `DRIVER READY` and names
   *SoundShare Virtual Audio*.
3. Press **Use & set as default**. The app sets the endpoint as Windows' default output (console,
   multimedia and communications roles), switches capture to it, and restarts the fan-out if it
   was already running.
4. Every app now plays into the virtual speaker; SoundShare delivers that audio to your armed
   outputs.

If no SoundShare driver is present, the same panel lists any compatible virtual endpoint it finds
(VB-Cable, VoiceMeeter, FxSound) and still offers **Use & set as default**. With no virtual device
at all, the app falls back to capturing whatever Windows is currently playing to — that mode needs
no driver.

## Notes and limits

- The endpoint is render-only on purpose: SoundShare only needs to *read* what apps play.
- Sample rate/format is whatever the audio engine negotiates (48 kHz float by default); the fan-out
  resamples per output, so mixing 44.1 kHz and 48 kHz sinks still works.
- DRM-protected streams still cannot be captured, same as any other loopback source.
- Test signing must stay enabled for as long as the self-signed driver is installed.
