using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using MultiEngine.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MultiEngine.BepInEx
{
    [BepInPlugin(Guid, "Multi Engine", "0.1.0")]
    public sealed class MultiEnginePlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.multiengine.core";
        public const string PlayerPrefab = "player";

        internal static ManualLogSource Log;

        ConfigEntry<string> _name, _address;
        ConfigEntry<int> _port, _maxPlayers;
        ConfigEntry<KeyCode> _menuKey;

        NetSession _session;
        UdpTransport _transport;
        IGameAdapter _adapter;
        readonly NetEvents _events = new NetEvents();

        NetEntity _localAvatar;
        Transform _localPlayer;
        AnimatorSync _localAnim;
        readonly Dictionary<uint, (GameObject go, AnimatorSync anim, bool spawned)> _proxies = new Dictionary<uint, (GameObject, AnimatorSync, bool)>();

        bool _showMenu;
        string _status = "Offline";
        Rect _window = new Rect(20, 20, 300, 320);

        void Awake()
        {
            Log = Logger;
            _name = Config.Bind("Player", "Name", Environment.UserName, "Name shown to other players");
            _address = Config.Bind("Network", "Address", "127.0.0.1", "Host address to join");
            _port = Config.Bind("Network", "Port", 27560, "UDP port (host must forward it, or use a VPN like Tailscale/ZeroTier)");
            _maxPlayers = Config.Bind("Network", "MaxPlayers", 4, "Including the host");
            _menuKey = Config.Bind("UI", "MenuKey", KeyCode.F8, "Toggle the Multi Engine menu");

            _adapter = PickAdapter();
            Log.LogInfo($"Multi Engine 0.1.0 using adapter {_adapter.GetType().FullName} ({_adapter.GameId} v{_adapter.Version})");
            SceneManager.activeSceneChanged += (_, __) =>
            {
                WorldIds.ClearCache();
                ForgetLocalAvatar();
            };
        }

        /// <summary>Adapters are plain classes in any loaded plugin assembly; the first one that matches the game wins.</summary>
        static IGameAdapter PickAdapter()
        {
            var candidates = new List<IGameAdapter>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var t in types)
                {
                    if (t.IsAbstract || t.IsInterface || !typeof(IGameAdapter).IsAssignableFrom(t) || t == typeof(GenericUnityAdapter)) continue;
                    if (t.GetConstructor(Type.EmptyTypes) == null) continue;
                    try { candidates.Add((IGameAdapter)Activator.CreateInstance(t)); }
                    catch (Exception e) { Log.LogWarning($"adapter {t.FullName} failed to construct: {e.Message}"); }
                }
            }
            foreach (var a in candidates)
            {
                try { if (a.Matches()) return a; }
                catch (Exception e) { Log.LogWarning($"adapter {a.GetType().FullName}.Matches threw: {e.Message}"); }
            }
            return new GenericUnityAdapter();
        }

        NetSession NewSession()
        {
            _transport = new UdpTransport();
            var s = new NetSession(_transport, new SessionConfig
            {
                GameId = _adapter.GameId,
                ContentVersion = _adapter.Version,
                PlayerName = _name.Value,
                MaxPlayers = _maxPlayers.Value,
            });
            s.Started += () =>
            {
                _status = s.IsHost ? $"Hosting on UDP {_port.Value}" : $"Joined as #{s.LocalPlayerId}";
                _events.Bind(s);
                try { _adapter.OnSessionStarted(s, _events); }
                catch (Exception e) { Log.LogError($"adapter OnSessionStarted failed: {e}"); }
            };
            s.Ended += reason =>
            {
                _status = "Offline (" + reason + ")";
                Log.LogInfo("session ended: " + reason);
                Cleanup();
            };
            s.PlayerJoined += p => Log.LogInfo($"{p.Name} joined");
            s.PlayerLeft += p => Log.LogInfo($"{p.Name} left");
            s.EntitySpawned += OnEntitySpawned;
            s.EntityDespawned += e => DestroyProxy(e.NetId);
            s.EventReceived += _events.Dispatch;
            return s;
        }

        void StartHost()
        {
            _session = NewSession();
            try { _session.Host(_port.Value); }
            catch (Exception e) { _status = "Host failed: " + e.Message; _session = null; }
        }

        void StartJoin()
        {
            _session = NewSession();
            _status = $"Connecting to {_address.Value}:{_port.Value}...";
            try { _session.Join(_address.Value, _port.Value); }
            catch (Exception e) { _status = "Join failed: " + e.Message; _session = null; }
        }

        void Cleanup()
        {
            try { _adapter.OnSessionEnded(); }
            catch (Exception e) { Log.LogError($"adapter OnSessionEnded failed: {e}"); }
            foreach (var id in _proxies.Keys.ToList()) DestroyProxy(id);
            _events.Clear();
            _localAvatar = null;
            _localPlayer = null;
            _localAnim = null;
        }

        void OnDestroy() => _session?.Leave();

        void Update()
        {
            if (Input.GetKeyDown(_menuKey.Value)) _showMenu = !_showMenu;
            if (_session == null) return;

            _session.Update(Time.unscaledDeltaTime);
            if (_session == null || !_session.IsActive) return;

            SyncLocalAvatar();
            ApplyRemoteProxies();

            try { _adapter.Tick(_session); }
            catch (Exception e) { Log.LogError($"adapter Tick failed: {e}"); }
        }

        void SyncLocalAvatar()
        {
            if (_localPlayer == null)
            {
                if (_localAvatar != null) ForgetLocalAvatar();
                if (!_adapter.IsGameplayReady()) return;
                _localPlayer = _adapter.FindLocalPlayer();
                if (_localPlayer == null) return;
                var anim = _adapter.FindLocalAnimator(_localPlayer);
                _localAnim = anim != null ? new AnimatorSync(anim) : null;
                _localAvatar = _session.SpawnLocal(PlayerPrefab, Capture());
                // proxies created before our player existed used a capsule; nothing to redo, they stay valid
                return;
            }
            _session.SetState(_localAvatar.NetId, Capture());
        }

        EntityState Capture()
        {
            var s = new EntityState
            {
                Position = _localPlayer.position.ToNet(),
                Rotation = _localPlayer.rotation.ToNet(),
            };
            var cc = _localPlayer.GetComponent<CharacterController>();
            if (cc != null) { s.HasVelocity = true; s.Velocity = cc.velocity.ToNet(); }
            _localAnim?.Capture(ref s);
            return s;
        }

        void ForgetLocalAvatar()
        {
            if (_localAvatar != null && _session != null && _session.IsActive) _session.DespawnLocal(_localAvatar.NetId);
            _localAvatar = null;
            _localPlayer = null;
            _localAnim = null;
        }

        void OnEntitySpawned(NetEntity e)
        {
            GameObject go;
            if (e.PrefabKey == PlayerPrefab)
            {
                _session.Players.TryGetValue(e.OwnerId, out var owner);
                go = _adapter.CreateRemotePlayer(owner ?? new PlayerInfo { Id = e.OwnerId, Name = "?" }, _localPlayer);
            }
            else
            {
                go = _adapter.CreateRemoteEntity(e);
            }
            if (go == null) return;
            var anim = go.GetComponentInChildren<Animator>();
            // level objects bound by path belong to the game; only proxies we created get destroyed later
            bool spawned = e.PrefabKey == null || !e.PrefabKey.StartsWith(WorldIds.ScenePrefix);
            _proxies[e.NetId] = (go, anim != null ? new AnimatorSync(anim) : null, spawned);
        }

        void ApplyRemoteProxies()
        {
            foreach (var kv in _proxies)
            {
                var (go, anim, _) = kv.Value;
                if (go == null || !_session.TrySampleRemote(kv.Key, out var s)) continue;
                go.transform.SetPositionAndRotation(s.Position.ToUnity(), s.Rotation.ToUnity());
                anim?.Apply(s);
            }
        }

        void DestroyProxy(uint id)
        {
            if (!_proxies.TryGetValue(id, out var p)) return;
            _proxies.Remove(id);
            if (p.go != null && p.spawned) Destroy(p.go);
        }

        // ---------- overlay ----------

        void OnGUI()
        {
            if (!_showMenu) return;
            _window = GUILayout.Window(0x4D45, _window, DrawWindow, "Multi Engine");
        }

        void DrawWindow(int id)
        {
            GUILayout.Label($"Adapter: {_adapter.GameId}");
            GUILayout.Label("Status: " + _status);
            bool online = _session != null && (_session.IsActive || _transport.IsRunning);

            if (!online)
            {
                GUILayout.Label("Name");
                _name.Value = GUILayout.TextField(_name.Value, 24);
                GUILayout.Label("Host address");
                _address.Value = GUILayout.TextField(_address.Value, 64);
                GUILayout.Label("Port");
                if (int.TryParse(GUILayout.TextField(_port.Value.ToString(), 5), out int port) && port > 0 && port < 65536) _port.Value = port;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Host")) StartHost();
                if (GUILayout.Button("Join")) StartJoin();
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.Label("Players");
                foreach (var p in _session.Players.Values)
                    GUILayout.Label($"  {(p.IsHost ? "[host] " : "")}{p.Name}{(p.Id == _session.LocalPlayerId ? " (you)" : "")}");
                if (GUILayout.Button("Leave")) _session.Leave();
            }
            GUI.DragWindow();
        }
    }
}
