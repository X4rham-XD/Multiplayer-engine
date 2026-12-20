Multi Engine 0.1.0 co-op for DreadOut Demo (includes the BepInEx 5 x86 loader)

Easiest: install it with the Multi Engine installer. By hand:
1. Close the game.
2. Copy everything in this folder into the game folder, next to "DreadOutDemo.exe"
   (for example D:\SteamLibrary\steamapps\common\DreadOut Demo). Say yes to merge/replace.
3. Launch the game from Steam.

Playing together (direct IP for now):
- Host: press F8 (in the menu or in game). Forward UDP port 27560 on your router, or have everyone join the
  same VPN (Tailscale, ZeroTier or Radmin VPN) and give your friends that address.
- Friends: after the first launch, open BepInEx\config\dev.multiengine.core.cfg, set Address to the host's IP,
  then press F9. When the host is in a level, you are taken to it automatically.
- F10 leaves. Everyone needs the same Multi Engine version and their own copy of the game.

Testing two copies on ONE PC: leave Address = 127.0.0.1, start the game twice, press F8 in one and F9 in the other.

0.1.0: first version. Players see each other as Linda with her animations and a name tag; clients follow the host's level.
       Ghosts, doors and story events still run separately on each PC.
