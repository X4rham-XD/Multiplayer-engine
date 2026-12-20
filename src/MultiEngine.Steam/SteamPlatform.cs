using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;

namespace MultiEngine.Steam
{
    /// <summary>
    /// Steam client lifetime, lobbies and invites. Everything runs on the caller's thread: callbacks are pumped by
    /// <see cref="Update"/>, and Steam's async results are polled there too (never awaited), so game code is never
    /// touched from a thread-pool thread.
    /// Flow: host calls <see cref="HostLobby"/>, then <see cref="OpenInviteOverlay"/>. A friend accepts in Steam;
    /// their game raises <see cref="JoinRequested"/> with the host's SteamID (also when Steam launched the game with
    /// +connect_lobby), and they connect a <see cref="SteamTransport"/> to it.
    /// </summary>
    public static class SteamPlatform
    {
        public const string LobbyKey = "multiengine";

        static readonly List<Action> Pending = new List<Action>();
        static Lobby? _lobby;
        static bool _hooked;

        public static bool IsReady => SteamClient.IsValid;
        public static ulong LocalSteamId => IsReady ? SteamClient.SteamId.Value : 0;
        public static string LocalName => IsReady ? SteamClient.Name : null;
        public static ulong LobbyId => _lobby?.Id.Value ?? 0;

        /// <summary>Host SteamID to connect to, and the lobby it came from.</summary>
        public static event Action<ulong, ulong> JoinRequested;
        public static event Action<string> Log;

        /// <summary>
        /// Start the Steam API. appId 0 means "the game Steam launched" (the SteamAppId environment variable, then
        /// steam_appid.txt next to the game). nativeDir is the folder holding steam_api64.dll.
        /// </summary>
        public static bool Init(uint appId, string nativeDir, string gameDir, out string error)
        {
            error = null;
            if (IsReady) return true;
            try
            {
                if (appId == 0) appId = DetectAppId(gameDir);
                if (appId == 0) { error = "no Steam app id (launch the game from Steam, or set Steam.AppId)"; return false; }
                PreloadNative(nativeDir);
                SteamClient.Init(appId, asyncCallbacks: false);
                if (!SteamClient.IsValid) { error = "Steam API did not start"; return false; }
                Hook();
                SteamNetworkingUtils.InitRelayNetworkAccess(); // warm the relay network so the first connect is quick
                Log?.Invoke($"Steam ready: {SteamClient.Name} ({SteamClient.SteamId.Value}), app {appId}");
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        /// <summary>Call every frame from the main thread.</summary>
        public static void Update()
        {
            if (!IsReady) return;
            SteamClient.RunCallbacks();
            if (Pending.Count == 0) return;
            var run = Pending.ToArray();
            Pending.Clear();
            foreach (var a in run) a();
        }

        public static void Shutdown()
        {
            LeaveLobby();
            if (IsReady) SteamClient.Shutdown();
        }

        /// <summary>Create a friends-only lobby advertising this game; done(lobbyId) or done(0) on failure.</summary>
        public static void HostLobby(int maxPlayers, string gameId, Action<ulong> done)
        {
            LeaveLobby();
            Poll(SteamMatchmaking.CreateLobbyAsync(maxPlayers), result =>
            {
                if (result == null) { done(0); return; }
                var lobby = result.Value;
                lobby.SetFriendsOnly();
                lobby.SetJoinable(true);
                lobby.SetData(LobbyKey, gameId ?? "");
                _lobby = lobby;
                SteamFriends.SetRichPresence("status", "Hosting co-op (Multi Engine)");
                SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobby.Id.Value);
                done(lobby.Id.Value);
            });
        }

        public static void OpenInviteOverlay()
        {
            if (_lobby != null) SteamFriends.OpenGameInviteOverlay(_lobby.Value.Id);
        }

        /// <summary>Join a lobby by id, then raise <see cref="JoinRequested"/> with its owner.</summary>
        public static void JoinLobby(ulong lobbyId)
        {
            if (!IsReady || lobbyId == 0) return;
            LeaveLobby();
            Poll(SteamMatchmaking.JoinLobbyAsync(lobbyId), result =>
            {
                if (result == null) { Log?.Invoke("Could not join that Steam lobby (full, closed or not a friend)"); return; }
                var lobby = result.Value;
                _lobby = lobby;
                var owner = lobby.Owner.Id.Value;
                if (owner == 0 || owner == LocalSteamId) { Log?.Invoke("Lobby has no host to connect to"); return; }
                JoinRequested?.Invoke(owner, lobby.Id.Value);
            });
        }

        public static void LeaveLobby()
        {
            if (_lobby == null) return;
            try { _lobby.Value.Leave(); } catch { }
            _lobby = null;
            if (IsReady) SteamFriends.ClearRichPresence();
        }

        /// <summary>The +connect_lobby id Steam passes when a friend accepted an invite before the game was running.</summary>
        public static ulong LobbyFromCommandLine(string[] args)
        {
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out var id)) return id;
            return 0;
        }

        static void Hook()
        {
            if (_hooked) return;
            _hooked = true;
            SteamFriends.OnGameLobbyJoinRequested += (lobby, friend) => JoinLobby(lobby.Id.Value);
            SteamFriends.OnGameRichPresenceJoinRequested += (friend, connect) =>
            {
                var id = LobbyFromCommandLine((connect ?? "").Split(' '));
                if (id != 0) JoinLobby(id);
            };
        }

        static void Poll<T>(Task<T> task, Action<T> then)
        {
            void Check()
            {
                if (!task.IsCompleted) { Pending.Add(Check); return; }
                T value = default;
                if (task.Status == TaskStatus.RanToCompletion) value = task.Result;
                else Log?.Invoke("Steam call failed: " + task.Exception?.GetBaseException().Message);
                then(value);
            }
            Pending.Add(Check);
        }

        static uint DetectAppId(string gameDir)
        {
            if (uint.TryParse(Environment.GetEnvironmentVariable("SteamAppId"), out var id) && id != 0) return id;
            if (uint.TryParse(Environment.GetEnvironmentVariable("SteamGameId"), out id) && id != 0) return id;
            if (!string.IsNullOrEmpty(gameDir))
            {
                var txt = Path.Combine(gameDir, "steam_appid.txt");
                if (File.Exists(txt) && uint.TryParse(File.ReadAllText(txt).Trim(), out id)) return id;
            }
            return 0;
        }

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibraryW(string path);

        // Facepunch imports "steam_api64" by bare name; loading our copy first makes that name resolve to it.
        static void PreloadNative(string dir)
        {
            if (string.IsNullOrEmpty(dir) || Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            var path = Path.Combine(dir, IntPtr.Size == 8 ? "steam_api64.dll" : "steam_api.dll");
            if (File.Exists(path) && LoadLibraryW(path) == IntPtr.Zero)
                throw new DllNotFoundException($"could not load {path} (error {Marshal.GetLastWin32Error()})");
        }
    }
}
