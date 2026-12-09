# Changelog

> **CREDITS AND THIRD-PARTY TERMS — PLEASE READ**
> MKei ships human-drawn artwork, official Kasane Teto art used under its non-commercial terms, NAudio, RNNoise/RNNoise.NET, and the separate VB-Audio VB-CABLE donationware driver. The complete artist credits, licenses, and restrictions are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), attached to every release as a separate download and displayed by setup before installation. MKei is free, non-commercial software and is not affiliated with VB-Audio.
>
> - Kasane Teto is official art by 線 (Sen), character © TWINDRILL. Commercial use of this art or selling MKei is not covered by the stated permission.
> - VB-CABLE is a separate VB-Audio donationware driver, included as-is under VB-Audio's published bundling terms. Origin: [vb-cable.com](https://www.vb-cable.com/). Donations or license purchases are welcome if you find it useful.
> - Hyou-chan is credited under CC BY 3.0. RNNoise is BSD-3-Clause; RNNoise.NET and NAudio are MIT.
> - Optional Hi-Fi Cable is not bundled; obtain it from the [official VB-Audio page](https://vb-audio.com/Cable/).

## 4.4.0 — 2026-12-09

### Apps

- **Pinned apps**: the cards at the top of the Apps page are now apps you choose. Click **Pin** next to an app under All sources to add its card, and the **×** on a card to remove it. Pins are remembered per app. The built-in list of "common" apps is gone, so nothing is pinned until you pin it.
- **Scrolling fixed**: with many apps open, All sources showed a horizontal scrollbar next to the vertical one. Both the cards and All sources now scroll up and down only, with a slim scrollbar in your theme's colors (mouse wheel, dragging and clicking the track all work).

## 4.3.1 — 2026-12-01

- **Check for updates works again.** MKei now gets its updates from the new repository, [keibuildsthings/mkei](https://github.com/keibuildsthings/mkei). The old one (heyimnotkei/mkei) can't be reached by anyone else, so every update check failed with "404". Versions 4.0.1 to 4.3.0 still look in the old place: download 4.3.1 once by hand, and updates after that are automatic.

## 4.3.0 — 2026-12-01 (not released separately; included in 4.3.1)

### Apps

- **Settings → Stereo and mono apps play on**: choose the device that apps set to Stereo or Mono play on (default: the Windows default output). With a virtual surround device as the default (for example Razer's "7.1 Surround Sound"), pick your real headphones here so stereo apps sound like plain stereo instead of going through the surround effect; 5.1 and 7.1 apps still play on the default.
- Apps heard twice: some apps, most games included (for example Fortnite), choose their sound device only when they start, so they kept playing normally next to MKei's processed copy. MKei now detects this, shows "Heard twice: restart it" on the app, and explains that restarting the app fixes it.

## 4.2.1 — 2026-12-01 (not released separately; included in 4.3.1)

### Fixes

- If a microphone stopped working (unplugged, or its stream failed) while its Settings window was open, closing the window could erase that microphone's saved voice plugins, and clicking a plugin could crash MKei. The Settings window now closes with a message, and the plugins and their settings are kept.
- **Test (hear yourself)** in a microphone's Settings window no longer crashes MKei when the test can't start (for example while the Windows default output is a virtual cable); it shows the reason instead.
- Importing a voice filter no longer touches network locations: a plugin path on another computer (`\\server\share`, mapped network drives) or a relative path is ignored before Windows tries to reach it, so a shared filter file can't make Windows contact someone else's server.
- A malformed voice filter file (empty sections) shows "could not be imported" instead of an error.
- A plugin that outputs invalid audio (NaN or infinity) no longer silences the microphone for good through the pitch and echo tools.
- MKei's window no longer opens partly off-screen (for example after starting in the tray, or on a second monitor); it's moved onto the screen under the mouse pointer.

## 4.2.0 — 2026-11-20 (built, not released)

### Microphone

- **Voice plugins (VST3)**: load 64-bit VST3 effects into a microphone's chain from its Settings window (*Add plugin…*, *Open*, *Remove*). They run after the built-in tools, keep their settings per microphone, and show their own window.
- **Voice filters**: save a microphone's tool values and plugins (with their settings) to a `.mkvoice` file and import it again, for example on another computer. Plugins are looked up in the standard VST3 folder; a plugin from any other location is loaded only after you confirm it.
- **Gain**: a new input gain (−12 to +24 dB) applied before every other tool. Volume is now the final output level.

## 4.1.0 — 2026-11-20 (built, not released)

### Setup Wizard and updates

- New MKei Setup Wizard for installing and updating: Welcome, License Agreement, Select Components, Ready to Install, progress, and Completing pages, with formal wording throughout. The same wizard performs updates (and reinstalls), keeps your settings, and closes a running MKei for you.
- The wizard detects whether the VB-Audio Virtual Cable driver is already installed and only offers it when needed.
- "Launch MKei" at the end of the wizard starts MKei with normal user rights. If the driver was installed, the wizard offers a restart instead.
- Settings → Check for updates… compares your version with the latest GitHub release and can download and run the Setup Wizard.
- The uninstaller uses formal wording and confirms when MKei has been removed. No console windows appear during setup or uninstall.

### Microphone routing

- Fixed rising delay and periodic dropouts on the virtual mic: MKei now corrects for the mic and the virtual cable running at slightly different speeds, and keeps a small safety buffer.
- A routed mic whose stream dies (device reset, cable restarted) is now detected and reconnected automatically, and a failed connection retries every 15 seconds instead of giving up until the mic is replugged.
- Saved routed mics connect about 1 second after MKei starts (was 5 seconds).
- Switching a mic's routing no longer fails because the old connection still held the cable.
- Only one microphone can be routed at a time (the virtual mic is held exclusively so screen shares don't pick it up); routing a second mic switches over.
- Errors are shown in plain words on the mic card, including when another program has the cable in exclusive mode.
- The routed mic is sent in exclusive mode, so Discord / OBS screen shares no longer carry your mic a second time.

### Also

- Internal cleanup (about 150 fewer lines, same behaviour).

## 4.0.1 — 2026-11-19

### Installer

- Installs MKei under Program Files for all Windows users.
- Adds a shared Start-menu shortcut so the app appears in Windows search and PowerToys Run.
- Registers MKei in Windows Installed Apps and Revo Uninstaller, with a working uninstaller.
- Migrates the previous per-user install and shortcut when upgrading.
- Preserves per-user settings, themes, and mascot uploads when uninstalling.
- Shows the running app's version at the bottom of the Settings menu.

### Release

- Version bump for the machine-wide installer and app-discovery fix. Audio processing and bundled VB-CABLE driver remain the same.
- Release files: `MKei.4.0.1.Setup.exe` (app + VB-CABLE Driver Pack 46), `MKei.4.0.1.exe` (standalone), `THIRD-PARTY-NOTICES.txt`.

## 4.0.0 — 2026-11-19

Major overhaul: per-app audio layouts and effects, microphone processing, persistent routing, theme support, and custom per-page mascots.

- `MKei.4.0.0.Setup.exe` installs MKei and the required VB-CABLE driver in one package, showing the full third-party notices first. Reboot Windows after installing the driver.
- `MKei.4.0.0.exe` is the standalone app, for PCs that already have VB-CABLE.
- `THIRD-PARTY-NOTICES.txt` has the full credits, license texts, and required notices.
