# Multi Engine: design

Multi Engine adds drop-in co-op to single-player horror games through mods. It does not rewrite game binaries. It loads next to the game through an existing mod loader, finds the player and the important game objects, and keeps them in sync between a host and up to three friends.

## What "automatic" can and cannot mean

No tool can turn an arbitrary compiled game into a correct multiplayer game by itself. Every game keeps its state in its own way: AI, puzzles, scripted scares, saves and level streaming all differ. So Multi Engine automates the parts that are the same everywhere, and speeds up the part that is not:

| Layer | Automatic? | What it does |
|---|---|---|
| Detector | Yes | Identifies the engine, scripting backend, mod loader to use, anti-cheat, Steam app id. |
| Networking core | Yes | Host/join, player list, reliable and unreliable channels, interpolation, events. |
| Generic adapter | Yes, for Unity Mono | Players see each other walk around in any Unity Mono game, with animation. |
| Scaffolder | Mostly | Reads the game's type and method names and writes an adapter with Harmony hooks for doors, items, enemies, saves. |
| Game adapter | No, a person finishes it | Reviews the generated hooks, fills in arguments, decides what the host owns. This is a few days per game, not months. |

## Architecture

```
            ┌──────────────── game process ────────────────┐
 BepInEx →  │ MultiEngine.BepInEx  (plugin: overlay, avatar │
            │   sync, animator sync, scene object sync)     │
            │        │ IGameAdapter                         │
            │        ▼                                      │
            │ <Game>Adapter  (generated, then hand-tuned:   │
            │   Harmony hooks → NetEvents, enemy tracking)  │
            │        │                                      │
            │ MultiEngine.Core  (engine-agnostic C#)        │
            │   NetSession → ITransport → UdpTransport      │
            └────────┼──────────────────────────────────────┘
                     │ UDP (direct IP / VPN today; Steam relay next)
                 other players
```

**MultiEngine.Core** (net472 for Unity Mono games, plus netstandard2.0; no dependencies, no engine references). It runs in Unity Mono, BepInEx 6 and, later, a UE4SS C++ bridge.

- `UdpTransport`: a non-blocking socket polled from the game loop. Unreliable channel for poses. Reliable ordered channel (sequence numbers, acks, RTT-based resend, receive window) for everything else. Keepalive and timeout. Tested to deliver 500 messages in order at 30% simulated packet loss.
- `NetSession`: the host is authoritative and relays all traffic, so clients never connect to each other. The handshake checks the protocol, the game id and the adapter version, and refuses a mismatch with a reason. Entity ids carry their owner in the top byte, so a client spawns its avatar without a round trip. The host drops state updates for entities the sender does not own, and it overwrites the claimed sender of events. Late joiners get every live entity replayed. Batches are split to stay under the 1200-byte datagram limit.
- `EntityState` + `SnapshotBuffer`: position, rotation packed into 32 bits (smallest-three, under 0.5° error), optional velocity, animator state and parameters. Remote entities play back 100 ms in the past, with clock-offset estimation and capped extrapolation.

**MultiEngine.BepInEx**: the Unity plugin. Press F8 for the host/join menu. It finds the local player through the adapter, replicates its transform and `Animator`, and builds remote players by cloning the local player's renderers with every script stripped (a capsule if the game has no player body). `WorldIds` names level objects by scene and hierarchy path, so "the cellar door" is the same object on every machine. `SceneReplicator` streams host-run objects such as monsters and binds them on clients, turning off their `NavMeshAgent`.

**Adapters**: one small plugin per game, implementing `IGameAdapter` (usually by subclassing `GameAdapterBase`). The scaffolder generates:
- `FindLocalPlayer` from the best-scoring player type,
- Harmony postfix hooks that broadcast actions (`Door.Open`, `Flashlight.Toggle`, `SaveManager.SaveGame`) with the object's `WorldIds` path, plus handlers that replay them on peers. `NetEvents.IsApplyingRemote` stops echo loops,
- Prefix patches that skip enemy `Update`/`FixedUpdate` on clients, so only the host's monster thinks,
- a host-side scan that registers enemies with `SceneReplicator`.

Hooks target methods by name through `AccessTools`, so the adapter compiles without any game DLL.

### Authority model for horror games

- The host owns the world: AI, scripted events, doors, pickups, save/checkpoint triggers.
- Each player owns their own avatar and flashlight.
- Clients send intents as events. The host applies them, then rebroadcasts.
- Player-scoped events (damage, death) are never replayed on the receiver's own player. They are surfaced for the adapter to show on the sender's proxy.

## Legal guardrails

These are built into the tools, not just written down.

1. **No game files are distributed.** Adapters reference game code by name only. The scaffolder reads metadata (type and method names), never method bodies, and copies nothing from the game. Release packages contain only Multi Engine assemblies.
2. **Anti-cheat means no.** The detector flags EasyAntiCheat, BattlEye, GameGuard, XIGNCODE3, Denuvo Anti-Cheat and Vanguard. The scaffolder refuses those games (exit code 2).
3. **Only target games whose terms allow mods.** Before we add a game, someone reads its EULA and the developer's modding statement, and links both in the adapter's README. Positive signals: official mod support, a Nexus/Thunderstore community the studio tolerates, or a public statement. If a studio objects, we drop the game.
4. **Every player must own the game.** Multi Engine runs inside each player's legit copy. No DRM bypass, no ownership checks removed, no shared builds.
5. **No monetization of a specific game's adapter** without the studio's permission. The core framework can be open source (MIT suggested).
6. **Single-player achievements and leaderboards** should be disabled while a session is active, so co-op doesn't pollute them. That's a follow-up item for the plugin.

This is engineering guidance, not legal advice. For anything commercial, have a lawyer read the target game's EULA.

## First target game

Criteria: Unity **Mono** (the scaffolder and plugin work today), single-player, horror, no anti-cheat, an active BepInEx scene, tolerant developer, compact levels, and one clear player controller.

Fan co-op mods already exist for some games, which proves the approach works and gives us prior art to study. Examples: [a Darkwood co-op mod](https://ixbt.games/en/news/2026/07/25/xorror-darkwood-polucil-kooperativnyi-rezim-blagodaria-modderu.html) (July 2026) and [a Fears to Fathom co-op mod](https://tudorek12345.github.io/fears-to-fathom-woodbury-getaway-mp-mod/). Those are poor first targets because co-op already exists there.

**Recommendation:** pick the first target by running `multiengine scan` on your own Steam library and choosing among the games marked `OK` (Unity Mono, no anti-cheat). Prefer short, linear, first-person horror with few enemies, where a co-op mod doesn't exist yet. Then do the EULA check in guardrail 3. No specific title's modding policy has been verified yet, so this doc doesn't name one as safe.

## Roadmap

1. **Done (v0.1):** detector, core networking, BepInEx plugin, scaffolder, tests.
2. **Done (v0.2):** IL2CPP plugin (BepInEx 6). Steam transport over SteamNetworkingSockets relay sockets (Facepunch.Steamworks): SteamID addressing, no port forwarding, friends-only lobbies, overlay invites, `+connect_lobby` launches. UHFPS-kit world sync: doors, pickups, level follow, late-join state.
3. **Next:** verify the Steam path with two real accounts; port the Steam transport into the Mono plugin; puzzles, cutscenes and scripted scares (trigger once for everyone); a visible player body instead of the capsule.
4. Disable single-player achievements during a session (guardrail 6).
5. Unreal through UE4SS (the detector marks these `planned`).
