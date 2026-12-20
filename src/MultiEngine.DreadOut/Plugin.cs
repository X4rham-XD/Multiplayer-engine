using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using MultiEngine.Core;
using UnityEngine;

namespace MultiEngine.DreadOut
{
    /// <summary>
    /// Multi Engine co-op for DreadOut Demo (Unity 4.0, Mono, BepInEx 5 x86).
    /// F8 host, F9 join the address in the config, F10 leave. Each player sees the others as Linda with her own animations,
    /// and clients follow the host into the level the host is playing.
    /// </summary>
    [BepInPlugin(Guid, "Multi Engine", Version)]
    public sealed class DreadOutPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.multiengine.core";
        public const string Version = "0.1.0";
        public const string GameId = "dreadout-demo";
        const string PlayerPrefab = "linda";
        const string SceneEvent = "do.scene";
        const string OfflineHelp = "F8 host, F9 join";

        internal static ManualLogSource L;
        ConfigEntry<string> _name, _address;
        ConfigEntry<int> _port, _maxPlayers;
        ConfigEntry<bool> _showOverlay, _followHost;

        NetSession _session;
        UdpTransport _transport;
        NetEntity _localAvatar;
        Linda _local;
        string _level = "";
        string _status = "Offline - " + OfflineHelp;
        string _followedLevel; // last host level we loaded, so a slow load is not started twice
        float _followAt;

        readonly Dictionary<uint, Proxy> _proxies = new Dictionary<uint, Proxy>();
        readonly Dictionary<byte, SceneInfo> _scenes = new Dictionary<byte, SceneInfo>();
        readonly NetWriter _w = new NetWriter(64);
        static readonly uint SceneHash = Hash.Fnv1a(SceneEvent);

        struct SceneInfo { public string Level; public bool InGame; }

        void Awake()
        {
            L = Logger;
            _name = Config.Bind("Player", "Name", "", "Name shown to other players (empty = your Windows user name)");
            _address = Config.Bind("Network", "Address", "127.0.0.1", "Host IP address that F9 joins");
            _port = Config.Bind("Network", "Port", 27560, "UDP port (the host forwards it, or everyone uses Tailscale/ZeroTier/Radmin VPN)");
            _maxPlayers = Config.Bind("Network", "MaxPlayers", 4, "Including the host");
            _followHost = Config.Bind("Sync", "FollowHostLevel", true, "Clients load the level the host is playing");
            _showOverlay = Config.Bind("UI", "ShowOverlay", true, "Show the status box in the top-right corner");
            L.LogInfo("Multi Engine " + Version + " for DreadOut Demo loaded. " + OfflineHelp + ", F10 leave.");
            foreach (var a in Environment.GetCommandLineArgs())
            {
                if (a == "--me-host") _autoHost = true;
                else if (a == "--me-join") _autoJoin = true;
                else if (a.StartsWith("--me-level=")) _autoLevel = a.Substring("--me-level=".Length);
            }
        }

        // Test switches for one-PC play-testing: --me-host / --me-join start a session from the menu,
        // --me-level=N loads that level (number or name) as if the menu's Start was used.
        bool _autoHost, _autoJoin;
        string _autoLevel;

        void RunAutoStart()
        {
            if (Time.realtimeSinceStartup < 8f || _level.Length == 0) return;
            if (_autoHost) { _autoHost = false; StartHost(); }
            if (_autoJoin) { _autoJoin = false; StartJoin(); }
            if (_autoLevel != null)
            {
                var lvl = _autoLevel;
                _autoLevel = null;
                SetStatus("Test start: loading level " + lvl);
                Game.EnterGameplay();
                int n;
                if (int.TryParse(lvl, out n)) Application.LoadLevel(n); else Application.LoadLevel(lvl);
            }
        }

        void Update()
        {
            try
            {
                RunAutoStart();
                if (Input.GetKeyDown(KeyCode.F8)) StartHost();
                if (Input.GetKeyDown(KeyCode.F9)) StartJoin();
                if (Input.GetKeyDown(KeyCode.F10)) Leave();
                if (Input.GetKeyDown(KeyCode.F7)) SetStatus("Steam invites are not in this build yet. Share your IP and port " + _port.Value);

                if (Application.loadedLevelName != _level)
                {
                    _level = Application.loadedLevelName;
                    OnLevelChanged();
                }

                if (_session == null) return;
                _session.Update(Time.deltaTime > 0 ? Time.deltaTime : 0.016);
                if (_session == null || !_session.IsActive) return;
                SyncLocal();
                ApplyProxies();
            }
            catch (Exception e) { L.LogError(e); }
        }

        void OnApplicationQuit()
        {
            try { Leave(); } catch (Exception) { }
        }

        // ---------- session ----------

        string PlayerName()
        {
            var n = _name.Value;
            return n != null && n.Trim().Length > 0 ? n.Trim() : Environment.UserName;
        }

        NetSession NewSession()
        {
            if (_session != null) _session.Leave();
            _transport = new UdpTransport();
            var s = new NetSession(_transport, new SessionConfig
            {
                GameId = GameId,
                ContentVersion = Version,
                PlayerName = PlayerName(),
                MaxPlayers = _maxPlayers.Value,
            });
            s.Started += () =>
            {
                SetStatus(s.IsHost ? "Hosting on UDP port " + _port.Value : "Joined as #" + s.LocalPlayerId);
                AnnounceScene();
            };
            s.Ended += reason =>
            {
                SetStatus("Offline (" + reason + ") - " + OfflineHelp);
                foreach (var p in _proxies.Values) p.Destroy();
                _proxies.Clear();
                _scenes.Clear();
                _localAvatar = null;
                _followedLevel = null;
            };
            s.PlayerJoined += p =>
            {
                L.LogInfo(p.Name + " joined");
                AnnounceScene(); // tell the newcomer where we are (the host's level pulls them in)
            };
            s.PlayerLeft += p => { L.LogInfo(p.Name + " left"); _scenes.Remove(p.Id); };
            s.EntitySpawned += OnEntitySpawned;
            s.EntityDespawned += e =>
            {
                Proxy p;
                if (_proxies.TryGetValue(e.NetId, out p)) { p.Destroy(); _proxies.Remove(e.NetId); }
            };
            s.EventReceived += OnEvent;
            return s;
        }

        void StartHost()
        {
            if (_session != null && _session.IsActive) return;
            _session = NewSession();
            try { _session.Host(_port.Value); }
            catch (Exception e) { SetStatus("Host failed: " + e.Message); _session = null; }
        }

        void StartJoin()
        {
            if (_session != null && _session.IsActive) return;
            _session = NewSession();
            SetStatus("Connecting to " + _address.Value + ":" + _port.Value + "...");
            try { _session.Join(_address.Value.Trim(), _port.Value); }
            catch (Exception e) { SetStatus("Join failed: " + e.Message); _session = null; }
        }

        void Leave()
        {
            if (_session != null) _session.Leave();
            _session = null;
        }

        void SetStatus(string s)
        {
            _status = s;
            L.LogInfo(s);
        }

        // ---------- levels ----------

        void OnLevelChanged()
        {
            L.LogInfo("level: " + _level);
            _local = null;
            if (_localAvatar != null && _session != null && _session.IsActive) _session.DespawnLocal(_localAvatar.NetId);
            _localAvatar = null;
            foreach (var p in _proxies.Values) p.DropBody(); // bodies were cloned from the old level's Linda
            AnnounceScene();
        }

        void AnnounceScene()
        {
            if (_session == null || !_session.IsActive) return;
            _w.Reset();
            _w.WriteString(_level);
            _w.WriteBool(_local != null);
            _session.SendEvent(SceneEvent, 0, _w.ToArray());
        }

        void OnEvent(GameEvent ev)
        {
            if (ev.NameHash != SceneHash || ev.Payload == null) return;
            var r = new NetReader(ev.Payload);
            var info = new SceneInfo { Level = r.ReadString() ?? "", InGame = r.ReadBool() };
            _scenes[ev.SenderId] = info;
            if (ev.SenderId == NetSession.HostPlayerId && !_session.IsHost) FollowHost(info);
        }

        /// <summary>Load the host's level the way the game's own Start/Continue does, once the host is actually playing.</summary>
        void FollowHost(SceneInfo host)
        {
            if (!_followHost.Value || !host.InGame || host.Level.Length == 0 || host.Level == _level) return;
            if (host.Level == _followedLevel && Time.realtimeSinceStartup < _followAt + 15f) return;
            _followedLevel = host.Level;
            _followAt = Time.realtimeSinceStartup;
            SetStatus("Following the host to " + host.Level);
            Game.EnterGameplay();
            Application.LoadLevel(host.Level);
        }

        // ---------- avatars ----------

        void SyncLocal()
        {
            if (_local == null || !_local.Alive)
            {
                _local = Linda.FindLocal();
                if (_local == null) return;
                L.LogInfo("local Linda found in " + _level);
                AnnounceScene();
            }
            var st = _local.Capture();
            if (_localAvatar == null) _localAvatar = _session.SpawnLocal(PlayerPrefab, st);
            else _session.SetState(_localAvatar.NetId, st);
        }

        void OnEntitySpawned(NetEntity e)
        {
            if (e.PrefabKey != PlayerPrefab) return;
            PlayerInfo owner;
            _session.Players.TryGetValue(e.OwnerId, out owner);
            _proxies[e.NetId] = new Proxy(owner != null ? owner.Name : "Player " + e.OwnerId, e.OwnerId);
        }

        void ApplyProxies()
        {
            foreach (var kv in _proxies)
            {
                var p = kv.Value;
                NetEntity ent;
                SceneInfo theirs;
                bool sameLevel = _local != null && _session.Entities.TryGetValue(kv.Key, out ent) &&
                                 (!_scenes.TryGetValue(ent.OwnerId, out theirs) || theirs.Level == _level);
                if (!sameLevel) { p.SetVisible(false); continue; }
                if (!p.HasBody && !p.Build(_local)) continue;
                EntityState s;
                if (!_session.TrySampleRemote(kv.Key, out s)) continue;
                p.SetVisible(true);
                p.Apply(s);
            }
        }

        void OnGUI()
        {
            if (!_showOverlay.Value) return;
            int lines = 1 + (_session != null && _session.IsActive ? _session.Players.Count : 0);
            float x0 = Screen.width - 370;
            GUI.Box(new Rect(x0, 10, 360, 26 + lines * 20), "Multi Engine");
            GUI.Label(new Rect(x0 + 8, 32, 350, 20), _status);
            if (_session == null || !_session.IsActive) return;
            int y = 52;
            foreach (var p in _session.Players.Values)
            {
                GUI.Label(new Rect(x0 + 8, y, 350, 20), (p.IsHost ? "[host] " : "") + p.Name + (p.Id == _session.LocalPlayerId ? " (you)" : ""));
                y += 20;
            }
            foreach (var p in _proxies.Values) p.DrawTag();
        }
    }
}
