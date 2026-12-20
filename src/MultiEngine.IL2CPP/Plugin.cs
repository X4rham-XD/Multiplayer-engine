using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using MultiEngine.Core;
using MultiEngine.Steam;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// BepInEx 6 entry point for IL2CPP games. IL2CPP builds often strip IMGUI widgets and the legacy Input class,
    /// so control is by hotkeys and the overlay is labels only:
    /// F8 host, F7 invite Steam friends, F9 join the address in the config, F10 leave.
    /// Accepting a Steam invite joins automatically.
    /// </summary>
    [BepInPlugin(Guid, "Multi Engine", Version)]
    public sealed class MultiEngineIl2CppPlugin : BasePlugin
    {
        public const string Guid = "dev.multiengine.core";
        public const string Version = "0.4.0";

        internal static ManualLogSource L;
        internal static ConfigEntry<string> Name, Address, TransportKind;
        internal static ConfigEntry<int> Port, MaxPlayers;
        internal static ConfigEntry<uint> SteamAppId;
        internal static ConfigEntry<bool> ShowOverlay, FollowHostLevel;
        internal static string PluginDir;

        public override void Load()
        {
            L = Log;
            PluginDir = Path.GetDirectoryName(typeof(MultiEngineIl2CppPlugin).Assembly.Location);
            Name = Config.Bind("Player", "Name", "", "Name shown to other players (empty = your Steam name, else your Windows user name)");
            TransportKind = Config.Bind("Network", "Transport", "steam",
                "steam = invite friends through Steam, no port forwarding (falls back to udp if Steam is not running); udp = direct IP");
            Address = Config.Bind("Network", "Address", "127.0.0.1", "What F9 joins: an IP address (udp) or a host's SteamID64 (steam)");
            Port = Config.Bind("Network", "Port", 27560, "UDP port for direct IP play (host must forward it, or use Tailscale/ZeroTier)");
            MaxPlayers = Config.Bind("Network", "MaxPlayers", 4, "Including the host");
            SteamAppId = Config.Bind("Steam", "AppId", 0u, "0 = the game Steam launched. Every player must own this app on Steam.");
            ShowOverlay = Config.Bind("UI", "ShowOverlay", true, "Show the status overlay in the top-left corner");
            FollowHostLevel = Config.Bind("Sync", "FollowHostLevel", true, "Clients load the level the host is in");
            ObjectiveSync.Install(new HarmonyLib.Harmony(Guid));
            AddComponent<MultiEngineRunner>(); // registers the type with IL2CPP and puts it on a DontDestroyOnLoad object
            L.LogInfo($"Multi Engine {Version} (IL2CPP) loaded for {Application.productName}. F8 host, F7 invite, F9 join {Address.Value}, F10 leave.");
        }
    }

    public sealed class MultiEngineRunner : MonoBehaviour
    {
        public MultiEngineRunner(IntPtr ptr) : base(ptr) { }

        const string PlayerPrefab = "player";

        static NetSession _session;
        static ITransport _transport;
        static bool _steamTried, _steamOk, _hostingLobby;
        static NetEntity _localAvatar;
        static Transform _localPlayer;
        static int _sceneHandle;
        static string _status = "Offline - F8 host, F9 join";
        const string OfflineHelp = "F8 host, F9 join";
        static readonly Dictionary<uint, GameObject> Proxies = new Dictionary<uint, GameObject>();
        static readonly Dictionary<uint, string> ProxyNames = new Dictionary<uint, string>();

        void Update()
        {
            try
            {
                EnsureSteam();
                if (_steamOk) SteamPlatform.Update();

                if (Keys.Pressed(Keys.Host)) StartHost();
                if (Keys.Pressed(Keys.Invite)) Invite();
                if (Keys.Pressed(Keys.Join)) StartJoin(MultiEngineIl2CppPlugin.Address.Value);
                if (Keys.Pressed(Keys.Leave)) Leave();

                int scene = SceneManager.GetActiveScene().handle;
                if (scene != _sceneHandle)
                {
                    _sceneHandle = scene;
                    ForgetLocalAvatar();
                    UhfpsSync.OnSceneChanged();
                    UhfpsSync.AnnounceScene(_session);
                }

                if (_session == null) return;
                _session.Update(Time.unscaledDeltaTime);
                if (!_session.IsActive) return;
                SyncLocalAvatar();
                ApplyProxies();
                UhfpsSync.Tick(_session);
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogError(e);
            }
        }

        // Quitting the game used to drop the link silently, so the other side waited ~10 s and logged a Timeout.
        void OnApplicationQuit()
        {
            try { Leave(); if (_steamOk) SteamPlatform.Shutdown(); }
            catch (Exception) { }
        }

        void OnGUI()
        {
            if (!MultiEngineIl2CppPlugin.ShowOverlay.Value) return;
            try
            {
                int lines = 1 + (_session != null && _session.IsActive ? _session.Players.Count : 0);
                float x0 = Screen.width - 370; // top-right: the game draws its objectives in the top-left
                GUI.Box(new Rect(x0, 10, 360, 26 + lines * 20), "Multi Engine");
                GUI.Label(new Rect(x0 + 8, 32, 350, 20), _status);
                if (_session == null || !_session.IsActive) return;
                foreach (var kv in Proxies)
                    if (kv.Value != null && ProxyNames.TryGetValue(kv.Key, out var tag)) ProxyLook.DrawTag(kv.Value.transform, tag, RemoteBody.IsBody(kv.Value) ? 2.0f : 1.2f);
                int y = 52;
                foreach (var p in _session.Players.Values)
                {
                    GUI.Label(new Rect(x0 + 8, y, 350, 20), $"{(p.IsHost ? "[host] " : "")}{p.Name}{(p.Id == _session.LocalPlayerId ? " (you)" : "")}");
                    y += 20;
                }
            }
            catch (Exception)
            {
                MultiEngineIl2CppPlugin.ShowOverlay.Value = false; // IMGUI stripped from this build; keep the log as the UI
                MultiEngineIl2CppPlugin.L.LogWarning("IMGUI unavailable in this game, overlay disabled. Status goes to the BepInEx console.");
            }
        }

        static void SetStatus(string s)
        {
            _status = s;
            MultiEngineIl2CppPlugin.L.LogInfo(s);
        }

        static void EnsureSteam()
        {
            if (_steamTried) return;
            _steamTried = true;
            if (!string.Equals(MultiEngineIl2CppPlugin.TransportKind.Value, "steam", StringComparison.OrdinalIgnoreCase)) return;
            SteamPlatform.Log += m => MultiEngineIl2CppPlugin.L.LogInfo(m);
            SteamPlatform.JoinRequested += (hostId, lobbyId) =>
            {
                MultiEngineIl2CppPlugin.L.LogInfo($"Joining Steam lobby {lobbyId} hosted by {hostId}");
                StartJoin(hostId.ToString(), fromLobby: true);
            };
            _steamOk = SteamPlatform.Init(MultiEngineIl2CppPlugin.SteamAppId.Value, MultiEngineIl2CppPlugin.PluginDir,
                                          Path.GetDirectoryName(Application.dataPath), out var err);
            if (!_steamOk)
            {
                SetStatus("Steam unavailable (" + err + "), using direct IP - " + OfflineHelp);
                return;
            }
            SetStatus("Offline - F8 host, then F7 to invite Steam friends");
            var lobby = SteamPlatform.LobbyFromCommandLine(Environment.GetCommandLineArgs());
            if (lobby != 0) SteamPlatform.JoinLobby(lobby); // Steam launched us from an accepted invite
        }

        static bool UseSteam => _steamOk;

        static string PlayerName()
        {
            var n = MultiEngineIl2CppPlugin.Name.Value;
            if (!string.IsNullOrWhiteSpace(n)) return n;
            return (UseSteam ? SteamPlatform.LocalName : null) ?? Environment.UserName;
        }

        static NetSession NewSession(bool steam)
        {
            _session?.Leave();
            _transport = steam ? new SteamTransport(new FacepunchSocketLayer()) : new UdpTransport();
            var s = new NetSession(_transport, new SessionConfig
            {
                GameId = GameId(),
                ContentVersion = MultiEngineIl2CppPlugin.Version,
                PlayerName = PlayerName(),
                MaxPlayers = MultiEngineIl2CppPlugin.MaxPlayers.Value,
            });
            UhfpsSync.FollowHostLevel = MultiEngineIl2CppPlugin.FollowHostLevel.Value;
            s.Started += () =>
            {
                SetStatus(s.IsHost ? (steam ? "Hosting via Steam - F7 to invite friends" : $"Hosting on UDP {MultiEngineIl2CppPlugin.Port.Value}")
                                   : $"Joined as #{s.LocalPlayerId}");
                UhfpsSync.AnnounceScene(s);
            };
            s.Ended += reason =>
            {
                SetStatus("Offline (" + reason + ") - " + OfflineHelp);
                foreach (var go in Proxies.Values) if (go != null) Destroy(go);
                Proxies.Clear();
                ProxyNames.Clear();
                RemoteBody.ForgetAll();
                _localAvatar = null;
                _localPlayer = null;
                UhfpsSync.OnSessionEnded();
                if (steam) { SteamPlatform.LeaveLobby(); _hostingLobby = false; }
            };
            s.PlayerJoined += p =>
            {
                MultiEngineIl2CppPlugin.L.LogInfo($"{p.Name} joined");
                if (s.IsHost) UhfpsSync.AnnounceScene(s); // bring the newcomer to our level
            };
            s.PlayerLeft += p => { MultiEngineIl2CppPlugin.L.LogInfo($"{p.Name} left"); UhfpsSync.RemoteScenes.Remove(p.Id); };
            s.EventReceived += ev => UhfpsSync.OnEvent(s, ev);
            ObjectiveSync.Attach(s);
            s.EntitySpawned += OnEntitySpawned;
            s.EntityDespawned += e =>
            {
                if (Proxies.TryGetValue(e.NetId, out var go)) { RemoteBody.Forget(go); if (go != null) Destroy(go); Proxies.Remove(e.NetId); }
                ProxyNames.Remove(e.NetId);
            };
            return s;
        }

        static string GameId() => "unity:" + Application.productName;

        static void StartHost()
        {
            if ((_session != null && _session.IsActive) || _hostingLobby) return;
            if (!UseSteam)
            {
                _session = NewSession(steam: false);
                try { _session.Host(MultiEngineIl2CppPlugin.Port.Value); }
                catch (Exception e) { SetStatus("Host failed: " + e.Message); _session = null; }
                return;
            }
            _hostingLobby = true;
            SetStatus("Creating Steam lobby...");
            SteamPlatform.HostLobby(MultiEngineIl2CppPlugin.MaxPlayers.Value, GameId(), lobbyId =>
            {
                if (lobbyId == 0) { _hostingLobby = false; SetStatus("Steam lobby failed - " + OfflineHelp); return; }
                _session = NewSession(steam: true);
                try { _session.Host(0); }
                catch (Exception e) { SetStatus("Host failed: " + e.Message); _session = null; SteamPlatform.LeaveLobby(); _hostingLobby = false; }
            });
        }

        static void Invite()
        {
            if (!UseSteam) { SetStatus("Invites need Steam. Direct IP: give friends your address and port " + MultiEngineIl2CppPlugin.Port.Value); return; }
            if (_session == null || !_session.IsActive || !_session.IsHost) { SetStatus("Press F8 to host first, then F7 to invite"); return; }
            SteamPlatform.OpenInviteOverlay();
        }

        /// <summary>A 17-digit number is a SteamID64 (Steam transport); anything else is an IP for direct UDP.</summary>
        static void StartJoin(string address, bool fromLobby = false)
        {
            if (_session != null && _session.IsActive)
            {
                if (!fromLobby) return;
                _session.Leave(); // accepting an invite while in another session switches to the new one
            }
            bool steam = UseSteam && ulong.TryParse(address, out var id) && id > 76561197960265728UL;
            if (!steam && !fromLobby) SteamPlatform.LeaveLobby();
            _session = NewSession(steam);
            SetStatus(steam ? "Connecting through Steam..." : $"Connecting to {address}:{MultiEngineIl2CppPlugin.Port.Value}...");
            try { _session.Join(address, MultiEngineIl2CppPlugin.Port.Value); }
            catch (Exception e) { SetStatus("Join failed: " + e.Message); _session = null; }
        }

        static void Leave()
        {
            _session?.Leave();
            if (UseSteam) SteamPlatform.LeaveLobby();
            _hostingLobby = false;
        }

        static void SyncLocalAvatar()
        {
            if (_localPlayer == null)
            {
                if (_localAvatar != null) ForgetLocalAvatar();
                _localPlayer = PlayerFinder.Find();
                if (_localPlayer == null) return;
                MultiEngineIl2CppPlugin.L.LogInfo($"local player: {_localPlayer.name}");
                BodyProbe.LogOnce(_localPlayer);
                _localAvatar = _session.SpawnLocal(PlayerPrefab, Capture());
                return;
            }
            _session.SetState(_localAvatar.NetId, Capture());
        }

        static EntityState Capture()
        {
            var p = _localPlayer.position;
            var r = _localPlayer.rotation;
            // UHFPS may turn the camera rather than the player root; face where we look so the body turns with us
            var cam = Camera.main;
            if (cam != null && cam.transform.IsChildOf(_localPlayer)) r = Quaternion.Euler(0f, cam.transform.eulerAngles.y, 0f);
            var st = new EntityState { Position = new Vec3(p.x, p.y, p.z), Rotation = new Quat(r.x, r.y, r.z, r.w) };
            RemoteBody.CaptureLocal(ref st);
            return st;
        }

        static void ForgetLocalAvatar()
        {
            if (_localAvatar != null && _session != null && _session.IsActive) _session.DespawnLocal(_localAvatar.NetId);
            _localAvatar = null;
            _localPlayer = null;
            RemoteBody.ForgetLocal();
        }

        static void OnEntitySpawned(NetEntity e)
        {
            if (e.PrefabKey != PlayerPrefab) return;
            _session.Players.TryGetValue(e.OwnerId, out var owner);
            ProxyNames[e.NetId] = owner?.Name ?? ("Player " + e.OwnerId);
            Proxies[e.NetId] = MakeProxy(e.NetId, e.OwnerId);
        }

        static GameObject MakeProxy(uint netId, byte ownerId)
        {
            var name = "MultiEngine_Remote_" + (ProxyNames.TryGetValue(netId, out var n) ? n : ownerId.ToString());
            var go = RemoteBody.TrySpawn(name);
            if (go == null)
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Capsule); // until the game's body model is loaded
                go.name = name;
                var col = go.GetComponent<Collider>();
                if (col != null) Destroy(col);
                ProxyLook.Apply(go, ownerId);
            }
            DontDestroyOnLoad(go);
            return go;
        }

        static float _nextBodyUpgrade;

        /// <summary>Swap capsules for the real body once the game has loaded its player model (not loaded in the menu).</summary>
        static void UpgradeCapsules()
        {
            if (Time.unscaledTime < _nextBodyUpgrade) return;
            _nextBodyUpgrade = Time.unscaledTime + 2f;
            foreach (var id in new List<uint>(Proxies.Keys))
            {
                var old = Proxies[id];
                if (old != null && RemoteBody.IsBody(old)) continue;
                if (!_session.Entities.TryGetValue(id, out var ent)) continue;
                var body = RemoteBody.TrySpawn("MultiEngine_Remote_" + (ProxyNames.TryGetValue(id, out var n) ? n : ent.OwnerId.ToString()));
                if (body == null) return; // still no model in memory; try again later
                DontDestroyOnLoad(body);
                if (old != null) Destroy(old);
                Proxies[id] = body;
            }
        }

        static void ApplyProxies()
        {
            UpgradeCapsules();
            MoverSync.RemotePlayers.Clear();
            var here = SceneManager.GetActiveScene().name;
            foreach (var kv in Proxies)
            {
                if (kv.Value == null) continue;
                bool sameScene = !_session.Entities.TryGetValue(kv.Key, out var ent) ||
                                 !UhfpsSync.RemoteScenes.TryGetValue(ent.OwnerId, out var theirs) || theirs == here;
                if (kv.Value.activeSelf != sameScene) kv.Value.SetActive(sameScene);
                if (!sameScene || !_session.TrySampleRemote(kv.Key, out var s)) continue;
                MoverSync.RemotePlayers.Add(new Vector3(s.Position.X, s.Position.Y, s.Position.Z));
                if (RemoteBody.IsBody(kv.Value)) { RemoteBody.Apply(kv.Value, s); continue; }
                // capsule pivot is its centre; player roots usually sit at the feet
                kv.Value.transform.SetPositionAndRotation(new Vector3(s.Position.X, s.Position.Y + PlayerFinder.ProxyLift, s.Position.Z),
                                                          new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W));
            }
        }
    }
}
