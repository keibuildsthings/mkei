# MKei 4.0.1

This patch makes MKei install like a standard Windows application.

> **CREDITS AND THIRD-PARTY TERMS — PLEASE READ**
> MKei ships human-drawn artwork, official Kasane Teto art used under its non-commercial terms, NAudio, RNNoise/RNNoise.NET, and the separate VB-Audio VB-CABLE donationware driver. The complete artist credits, licenses, and restrictions are in [THIRD-PARTY-NOTICES.txt](https://github.com/heyimnotkei/mkei/releases/download/v4.0.1/THIRD-PARTY-NOTICES.txt), attached as a separate release download and displayed by setup before installation. MKei is free, non-commercial software and is not affiliated with VB-Audio.

## Installer and app discovery

- Installs under `C:\Program Files\MKei` for all users; setup requests administrator permission.
- Creates a common Start-menu shortcut, making MKei searchable by Windows and PowerToys Run.
- Adds the standard Windows uninstall registry entry, visible in Installed Apps and Revo Uninstaller.
- Removes the previous per-user program copy and shortcut during upgrade.
- Uninstall removes MKei, its shared shortcut, and its uninstall entry. Per-user preferences, themes, and mascot uploads are retained.
- The Settings menu shows the version of the running app.

The setup still bundles VB-CABLE Driver Pack 46. Optional Hi-Fi Cable remains a separate official download. Full art credits, third-party licenses, and restrictions remain in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and the installer's notice screen.
