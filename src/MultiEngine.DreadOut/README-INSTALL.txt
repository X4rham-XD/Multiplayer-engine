Multi Engine 0.2.0 co-op for DreadOut Demo (includes the BepInEx 5 x86 loader)

Easiest: install it with the Multi Engine installer. By hand:
1. Close the game.
2. Copy everything in this folder into the game folder, next to "DreadOutDemo.exe"
   (for example D:\SteamLibrary\steamapps\common\DreadOut Demo). Say yes to merge/replace.
3. Launch the game from Steam.

Playing together through Steam (no port forwarding):
- Start the game from Steam, so the Steam overlay works.
- Host: press F8 (in the menu or in game), then F7 to open Steam's invite list and invite friends.
- Friends: accept the invite in Steam. If the game is closed, Steam starts it and joins; if it is open, it joins
  right away. Friends can also right-click the host in the Steam friends list and choose Join Game.
- When the host is in a level, you are taken to it automatically. F10 leaves.
- Everyone needs the same Multi Engine version and their own copy of the game (the demo is free on Steam).

Direct IP instead (if Steam is not running, or Transport = udp in BepInEx\config\dev.multiengine.core.cfg):
- Host presses F8 and forwards UDP port 27560, or everyone joins the same VPN (Tailscale, ZeroTier or Radmin VPN).
- Friends set Address to the host's IP in BepInEx\config\dev.multiengine.core.cfg and press F9.
Testing two copies on ONE PC: set Transport = udp, leave Address = 127.0.0.1, start the game twice, press F8 in one
and F9 in the other.

0.2.0: Steam invites and Join Game (F7), no port forwarding needed. Name tags show even when the game's camera is
       not tagged as the main camera.
0.1.0: first version. Players see each other as Linda with her animations and a name tag; clients follow the host's level.
       Ghosts, doors and story events still run separately on each PC.
