# YGO Rogue Duelist – Xbox Dev Mode wrapper (personal use)

Unofficial UWP wrapper for [YGO Rogue Duelist](https://ygo-rogue.pages.dev/). It uses WebView2, the same Xbox packaging path as the working YouTube UWP app.

## Install

1. Download the `YgoRogueXbox-x64` artifact from GitHub Actions and unzip it if needed.
2. Inside you will find the `.msix`, `YgoRogueXbox.cer`, and `Dependencies\x64\*.appx`.
3. Xbox: Dev Mode → Device Portal → Add. Pick the `.msix`, tick optional packages, and add **every** `.appx` from `Dependencies\x64`.
4. If the install is refused, uninstall the old copy first. Each CI build uses version `1.0.<run>.0`.
5. Launch **YGO Rogue Duelist** from My games & apps.

The app opens the official web game. If the console is offline, use **Download game files**, a USB/SSD with `web-*.zip` (or an unzipped folder) at the top level, or **Choose game folder**.

## Controls

- Controller: the game's own Gamepad API support. The wrapper also forwards the Xbox pad in case WebView2 does not expose it.
- Keyboard: arrows, Enter, Space, Escape / B, Tab.
- View / Back on the pad is left to the game.

Personal use only. The game and its assets belong to Thronior / Konami.
