# MKei

MKei is a Windows audio app that processes each application's audio separately: channel layout (mono, stereo, 5.1, 7.1), volume, bass/mid/treble and pitch, per app, without changing your default output device. The current app version is **MKei 4.4.0**.

> **CREDITS AND THIRD-PARTY TERMS — PLEASE READ**
> MKei includes human-drawn artwork, Kasane Teto official art with non-commercial use terms, NAudio, RNNoise/RNNoise.NET, and the VB-Audio VB-CABLE donationware driver. Creators, licenses, notices, and restrictions are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). The setup displays the notices before installation and installs a copy beside MKei. MKei is free, non-commercial software and is not affiliated with VB-Audio.

## Requirements

- Windows 11, 64-bit. Per-app audio routing requires Windows build 21390 or later.
- [VB-AUDIO Virtual Cable](https://vb-audio.com/Cable/index.htm) for per-app routing.
- Optional, to route microphones to a virtual mic: VB-Audio's **Hi-Fi Cable** (same page, `HiFiCableAsioBridgeSetup`, free for end users). Install it separately as administrator and restart; it is not bundled with MKei. MKei then parks processed apps on Hi-Fi Cable and uses VB-CABLE's **CABLE Output** as the virtual mic. If you have VB-CABLE A+B (donationware), MKei uses **CABLE-A Output** instead. Testing and mic settings work without either.
- The published MKei executable is self-contained; a separate .NET runtime installation is not required.

## Install

1. Download and run the latest **MKei Setup.exe** from [Releases](https://github.com/keibuildsthings/mkei/releases/latest). Approve the administrator prompt to install MKei for all users. Read the credits and third-party terms shown before installation.
2. Setup offers to install VB-Audio's VB-CABLE driver. The bundled driver is donationware; its origin and support link are listed in the notices. Restart Windows after driver installation.
3. MKei is installed under Program Files, has a shared Start-menu shortcut, and appears in Windows Installed Apps and Revo Uninstaller. If VB-CABLE is already installed, use the standalone **MKei.exe** from the same release. The third-party notices are also a separate release download. If no binaries are published yet, build from source using the steps below.
4. Every app with audio open appears under **All sources**. Click **Pin** next to an app to keep it as a card under **Pinned**. Click one to open its editor.
5. Choose a **channel layout** to process that app, then adjust **volume**, **bass**, **mid**, **treble** and **pitch**. Changes apply live. Pick **Original** to stop processing it.

While an app is processed, its own output goes silently to **CABLE Input**. MKei captures that app's audio, processes it, and plays it on your default output device. Each app is processed separately, so different apps can use different layouts at the same time.

## Microphones

The **Microphones** tab shows up to two microphones. On each card:

- **Route to virtual mic** sends the processed microphone to the virtual mic, **CABLE Output** (or **CABLE-A Output** with VB-CABLE A+B). The note under the cards names the right one. Choose it as your microphone in Discord, OBS or games. One microphone can be routed at a time.
- **Volume** sets the microphone's level.
- **Test (hear yourself)** plays the processed microphone on your default output. Use headphones to avoid feedback.
- **Settings** opens the tools: gain, noise suppression ([RNNoise](https://github.com/xiph/rnnoise)), noise gate, bass/mid/treble, *level out my voice* (compressor), voice pitch, echo and volume, with a live level meter. Every tool is off at zero.
- **Voice plugins (VST3)**: in Settings, *Add plugin…* loads 64-bit VST3 effects into the microphone's chain, after the built-in tools. *Open* shows the plugin's own window. Plugins and their settings are remembered per microphone.
- **Voice filters**: *Save filter…* writes the microphone's tool values and plugins (with their settings) to a `.mkvoice` file; *Import filter…* applies one, for example on another computer. The plugins themselves are not inside the file and must be installed there too.

Microphone settings and routing are saved per microphone, and routed mics come back automatically when MKei starts.

## Settings

- **All off / Turn on** (left column, or **Processing off** in the tray menu) stops all processing at once, and turning it back on restores what was running.
- MKei remembers each app's layout, EQ, pitch and volume, and re-applies them automatically when the app plays again, even while MKei is in the tray.
- **Settings → Start with Windows** (off by default) starts MKei in the tray when you sign in.
- The Settings menu shows the version of the running app.
- Settings are stored in the registry under `HKCU\Software\MKei`, so they carry over when you update to a new build.

## Streaming and screen sharing

When you share your **whole screen** in Discord (Go Live) or capture desktop audio in OBS, viewers can hear processed apps **twice**. Screen sharing records every app on the PC whatever device it plays to, so it picks up both the app's original audio (parked on the cable) and MKei's processed copy. Windows gives MKei no way to hide either copy.

To avoid it, do one of these while streaming:

- **Share the app's window** instead of the whole screen. Discord then records only that app, once (its original sound, without MKei's effects).
- Click **All off** in MKei. Apps play normally and are heard once; **Turn on** brings your settings back afterwards.

Your routed microphone isn't affected: it is sent in a way screen sharing doesn't record, so viewers hear it only through your Discord mic.

## Themes

MKei's default look, **Futaba**, is an early-2000s anime-imageboard skin, with Hyou-chan as the Apps-page mascot and Kasane Teto (official illustration by 線, used under her non-commercial character guidelines) on the Microphones page. You can replace either one with your own image under **Settings → Mascot → Apps page / Microphones page**. Uploads are kept in `%APPDATA%\MKei\Mascot`, so they survive restarts and updates. **Nocturne** (the previous dark look) and **Sakura** (a pastel pink forum skin) are also built in. Switch between them with **Settings → Theme**. MKei restarts to apply the change.

Themes are `.css` files written as CSS custom properties: colours, font, corner radius and mascot images. MKei reads only the `--variables`; anything a theme leaves out keeps the Futaba value. [`Assets/Themes/futaba.css`](Assets/Themes/futaba.css) lists every variable with a comment; copy it, or [`sakura.css`](Assets/Themes/sakura.css), to start your own. Install one with **Settings → Theme → Import theme file…**. MKei copies it, and any images it references with `url("…")`, into `%APPDATA%\MKei\Themes`.

All artwork and third-party software are credited in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Please credit any art you add to a theme too. Include this notice file with every redistributed build.

## Build from source

Requirements: Windows and the .NET 8 SDK.

From the repository folder, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The script can also be started by its full path from another directory.

The script publishes a self-contained Windows x64 executable to `publish/` and archives every successful build in `releases/` as `MKei <version>.exe`. Run `powershell -ExecutionPolicy Bypass -File .\installer\build-setup.ps1` to create `MKei <version> Setup.exe`; it embeds the as-is VB-CABLE driver package and displays the third-party notices before installation. Build the app first and keep the verified Pack 46 archive at `installer\drivers\VBCABLE_Driver_Pack46.zip`. Optional Hi-Fi Cable is not bundled. The `releases/` folder is ignored by Git.

## Source

Repository: [keibuildsthings/mkei](https://github.com/keibuildsthings/mkei) (moved from heyimnotkei/mkei, which is no longer reachable). See [CHANGELOG.md](CHANGELOG.md). Third-party art, software licenses, and VB-CABLE donationware terms are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt); include that file when you distribute MKei.
