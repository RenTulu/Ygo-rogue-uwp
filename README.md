# YGO Rogue Duelist – Xbox Dev Mode wrapper (personal use)

1. Edit `GameUrl` in `MainPage.xaml.cs` to the game's direct URL
   (open the itch page, press Run game, then inspect the iframe `src`).
2. Push to GitHub. Actions builds the package -> download the artifact.
3. Xbox: Dev Mode -> open Device Portal in a browser -> Add -> pick the .appx,
   tick "Allow me to select optional packages" and add everything in `Dependencies/x64`.
4. Launch from "My games & apps" -> Dev Home / Dev apps.

Controls: Mouse/keyboard = custom cursor shows when you move the mouse, hides on keyboard nav / controller.
Controller = game's own controller support. View/Back button toggles a virtual pointer
(right stick move, A click, X right-click, left stick scroll).
Personal use only. The game and its assets belong to Thronior / Konami.
