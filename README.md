# YGO Rogue Duelist – Xbox Dev Mode wrapper (personal use)

1. Push to GitHub. Actions builds the package -> download the artifact.
2. Xbox: Dev Mode -> open Device Portal in a browser -> Add -> pick the `.msix`,
   tick "Allow me to select optional packages" and add everything in `Dependencies/x64`.
3. If install is refused, uninstall the old version first (the package version is `1.0.<build>.0`).
4. Launch from Dev Home. If game files are missing, use **Download game files**, USB, or Choose folder.

The wrapper hosts the official web build in WebView2. The game needs a modern browser engine
(ES modules, dynamic `import()`, and WebAssembly). The old UWP WebView cannot run it and stays
on the "Checking game files…" screen. Game files are copied into LocalState and served from
that mapped folder.

On Xbox Dev Mode, set this package's App type to **Game** (or turn on Treat UWP apps as games).
App mode is capped near 1 GB of RAM; Game mode can use about 5 GB. The wrapper defaults the
game to **Start sooner** so it does not preload every background into memory.

Controls: Mouse/keyboard = custom cursor shows when you move the mouse, hides on keyboard nav / controller.
Controller = game's own controller support. View/Back button toggles a virtual pointer
(right stick move, A click, X right-click, left stick scroll).
Personal use only. The game and its assets belong to Thronior / Konami.
