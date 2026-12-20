using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MultiEngine.DreadOut
{
    /// <summary>
    /// Steam for a 2013 Unity game. DreadOut runs on Mono 2 (.NET 3.5), where Facepunch.Steamworks cannot load, so this
    /// talks to Valve's flat C API in steam_api.dll (32-bit) directly. Callbacks use Steam's manual dispatch and are
    /// pumped from <see cref="Update"/> on the game's main thread.
    /// Flow is the same as The Gassal: the host makes a friends-only lobby and opens the invite overlay; a friend who
    /// accepts (or uses Join Game in the friends list) joins the lobby, and <see cref="JoinRequested"/> hands over the
    /// host's SteamID for <see cref="SteamP2PTransport"/>.
    /// </summary>
    public static class SteamApi
    {
        public const string LobbyKey = "multiengine";

        // Callback ids (k_iSteam*Callbacks + n).
        const int CbLobbyJoinRequested = 333, CbRichPresenceJoinRequested = 337;
        const int CbLobbyEnter = 504, CbLobbyCreated = 513;
        const int CbApiCallCompleted = 703;
        const int CbP2PSessionRequest = 1202, CbP2PSessionConnectFail = 1203;

        static int _pipe;
        static IntPtr _user, _friends, _matchmaking, _networking;
        static ulong _lobby;
        static readonly Dictionary<ulong, KeyValuePair<int, Action<IntPtr>>> Calls = new Dictionary<ulong, KeyValuePair<int, Action<IntPtr>>>();

        public static bool IsReady { get; private set; }
        public static ulong LocalSteamId { get; private set; }
        public static string LocalName { get; private set; }
        public static ulong LobbyId { get { return _lobby; } }
        internal static IntPtr Networking { get { return _networking; } }

        /// <summary>Host SteamID to connect to, and the lobby it came from.</summary>
        public static event Action<ulong, ulong> JoinRequested;
        public static event Action<string> Log;
        /// <summary>Someone opened a P2P session to us (the transport decides whether to accept).</summary>
        public static event Action<ulong> P2PSessionRequest;
        /// <summary>A P2P session could not be kept up (remote id, Steam's error code).</summary>
        public static event Action<ulong, int> P2PSessionFailed;

        /// <summary>
        /// Start the Steam API for appId. pluginsDir is the game's &lt;Game&gt;_Data\Plugins folder, where Unity 4's Mono
        /// looks for native libraries; our 32-bit steam_api.dll is installed there.
        /// </summary>
        public static bool Init(uint appId, string pluginsDir, out string error)
        {
            error = null;
            if (IsReady) return true;
            try
            {
                if (IntPtr.Size != 4) { error = "this build is for the 32-bit game"; return false; }
                var dll = Path.Combine(pluginsDir ?? "", "steam_api.dll");
                if (!File.Exists(dll)) { error = "steam_api.dll is missing from " + pluginsDir; return false; }
                if (LoadLibraryW(dll) == IntPtr.Zero) { error = "could not load steam_api.dll (error " + Marshal.GetLastWin32Error() + ")"; return false; }

                // Without these, Steam would need steam_appid.txt in the game folder when the game is not started from Steam.
                if (appId != 0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId")))
                {
                    Environment.SetEnvironmentVariable("SteamAppId", appId.ToString());
                    Environment.SetEnvironmentVariable("SteamGameId", appId.ToString());
                }

                if (!StartApi(out error)) return false;
                SteamAPI_ManualDispatch_Init();
                _pipe = SteamAPI_GetHSteamPipe();
                _user = Accessor("SteamAPI_SteamUser_v", 23, 19);
                _friends = Accessor("SteamAPI_SteamFriends_v", 18, 15);
                _matchmaking = Accessor("SteamAPI_SteamMatchmaking_v", 9, 9);
                _networking = Accessor("SteamAPI_SteamNetworking_v", 6, 6);
                if (_user == IntPtr.Zero || _friends == IntPtr.Zero || _matchmaking == IntPtr.Zero || _networking == IntPtr.Zero)
                {
                    SteamAPI_Shutdown();
                    error = "this steam_api.dll is missing an interface we need";
                    return false;
                }
                LocalSteamId = SteamAPI_ISteamUser_GetSteamID(_user);
                LocalName = Utf8(SteamAPI_ISteamFriends_GetPersonaName(_friends));
                IsReady = true;
                Say("Steam ready: " + LocalName + " (" + LocalSteamId + "), app " + appId);
                return true;
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        static bool StartApi(out string error)
        {
            error = null;
            try
            {
                var msg = Marshal.AllocHGlobal(1024);
                try
                {
                    Marshal.WriteByte(msg, 0, 0);
                    int r = SteamAPI_InitFlat(msg);
                    if (r == 0) return true;
                    var text = Utf8(msg);
                    error = r == 1 ? "Steam is not running or you are not signed in" + (text.Length > 0 ? " (" + text + ")" : "")
                                   : "Steam did not start (" + (text.Length > 0 ? text : "code " + r) + ")";
                    return false;
                }
                finally { Marshal.FreeHGlobal(msg); }
            }
            catch (EntryPointNotFoundException)
            {
                // Older steam_api.dll without SteamAPI_InitFlat.
                if (SteamAPI_Init()) return true;
                error = "Steam is not running or you are not signed in";
                return false;
            }
        }

        static IntPtr Accessor(string prefix, int newest, int oldest)
        {
            var lib = GetModuleHandleW("steam_api.dll");
            for (int v = newest; v >= oldest; v--)
            {
                var fn = GetProcAddress(lib, prefix + v.ToString("000"));
                if (fn == IntPtr.Zero) continue;
                var get = (AccessorFn)Marshal.GetDelegateForFunctionPointer(fn, typeof(AccessorFn));
                return get();
            }
            return IntPtr.Zero;
        }

        /// <summary>Call every frame from the main thread.</summary>
        public static void Update()
        {
            if (!IsReady) return;
            SteamAPI_ManualDispatch_RunFrame(_pipe);
            CallbackMsg msg;
            while (SteamAPI_ManualDispatch_GetNextCallback(_pipe, out msg))
            {
                try { Dispatch(msg); }
                catch (Exception e) { Say("Steam callback " + msg.Callback + " failed: " + e.Message); }
                finally { SteamAPI_ManualDispatch_FreeLastCallback(_pipe); }
            }
        }

        static void Dispatch(CallbackMsg msg)
        {
            var p = msg.Param;
            switch (msg.Callback)
            {
                case CbApiCallCompleted:
                {
                    ulong call = (ulong)Marshal.ReadInt64(p, 0);
                    int expected = Marshal.ReadInt32(p, 8);
                    int size = Marshal.ReadInt32(p, 12);
                    KeyValuePair<int, Action<IntPtr>> waiting;
                    if (!Calls.TryGetValue(call, out waiting)) return;
                    Calls.Remove(call);
                    var buf = Marshal.AllocHGlobal(Math.Max(size, 8));
                    try
                    {
                        bool failed;
                        bool ok = SteamAPI_ManualDispatch_GetAPICallResult(_pipe, call, buf, size, expected, out failed);
                        waiting.Value(ok && !failed && expected == waiting.Key ? buf : IntPtr.Zero);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                    return;
                }
                case CbLobbyJoinRequested:
                    JoinLobby((ulong)Marshal.ReadInt64(p, 0));
                    return;
                case CbRichPresenceJoinRequested:
                {
                    var connect = Utf8(new IntPtr(p.ToInt64() + 8));
                    var id = LobbyFromArgs(connect.Split(' '));
                    if (id != 0) JoinLobby(id);
                    return;
                }
                case CbP2PSessionRequest:
                    if (P2PSessionRequest != null) P2PSessionRequest((ulong)Marshal.ReadInt64(p, 0));
                    return;
                case CbP2PSessionConnectFail:
                    if (P2PSessionFailed != null) P2PSessionFailed((ulong)Marshal.ReadInt64(p, 0), Marshal.ReadByte(p, 8));
                    return;
            }
        }

        static void Await(ulong call, int callbackId, Action<IntPtr> then)
        {
            if (call == 0) { then(IntPtr.Zero); return; }
            Calls[call] = new KeyValuePair<int, Action<IntPtr>>(callbackId, then);
        }

        public static void Shutdown()
        {
            LeaveLobby();
            if (!IsReady) return;
            IsReady = false;
            Calls.Clear();
            try { SteamAPI_Shutdown(); } catch (Exception) { }
        }

        /// <summary>Create a friends-only lobby advertising this game; done(lobbyId) or done(0) on failure.</summary>
        public static void HostLobby(int maxPlayers, string gameId, Action<ulong> done)
        {
            if (!IsReady) { done(0); return; }
            LeaveLobby();
            Await(SteamAPI_ISteamMatchmaking_CreateLobby(_matchmaking, 1 /* friends only */, maxPlayers), CbLobbyCreated, r =>
            {
                ulong id = 0;
                if (r != IntPtr.Zero && Marshal.ReadInt32(r, 0) == 1 /* k_EResultOK */) id = (ulong)Marshal.ReadInt64(r, 8);
                if (id == 0) { Say("Steam could not create a lobby"); done(0); return; }
                _lobby = id;
                SteamAPI_ISteamMatchmaking_SetLobbyJoinable(_matchmaking, id, true);
                SteamAPI_ISteamMatchmaking_SetLobbyData(_matchmaking, id, LobbyKey, gameId ?? "");
                SteamAPI_ISteamFriends_SetRichPresence(_friends, "status", "Hosting co-op (Multi Engine)");
                SteamAPI_ISteamFriends_SetRichPresence(_friends, "connect", "+connect_lobby " + id);
                done(id);
            });
        }

        /// <summary>Steam's invite list for our lobby. Needs the Steam overlay, which is there when Steam started the game.</summary>
        public static bool OpenInviteOverlay()
        {
            if (!IsReady || _lobby == 0) return false;
            SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog(_friends, _lobby);
            return true;
        }

        /// <summary>Join a lobby by id, then raise <see cref="JoinRequested"/> with its owner.</summary>
        public static void JoinLobby(ulong lobbyId)
        {
            if (!IsReady || lobbyId == 0) return;
            LeaveLobby();
            Say("Joining Steam lobby " + lobbyId);
            Await(SteamAPI_ISteamMatchmaking_JoinLobby(_matchmaking, lobbyId), CbLobbyEnter, r =>
            {
                // LobbyEnter_t: lobby (0), permissions (8), locked (12), response (16); 1 = success.
                if (r == IntPtr.Zero || Marshal.ReadInt32(r, 16) != 1)
                {
                    Say("Could not join that Steam lobby (full, closed or not a friend)");
                    return;
                }
                _lobby = lobbyId;
                var owner = SteamAPI_ISteamMatchmaking_GetLobbyOwner(_matchmaking, lobbyId);
                if (owner == 0 || owner == LocalSteamId) { Say("That lobby has no host to connect to"); return; }
                if (JoinRequested != null) JoinRequested(owner, lobbyId);
            });
        }

        public static void LeaveLobby()
        {
            if (_lobby == 0) return;
            var id = _lobby;
            _lobby = 0;
            if (!IsReady) return;
            try
            {
                SteamAPI_ISteamMatchmaking_LeaveLobby(_matchmaking, id);
                SteamAPI_ISteamFriends_ClearRichPresence(_friends);
            }
            catch (Exception) { }
        }

        /// <summary>The +connect_lobby id Steam passes when a friend accepted an invite before the game was running.</summary>
        public static ulong LobbyFromArgs(string[] args)
        {
            ulong id;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out id)) return id;
            return 0;
        }

        static void Say(string m)
        {
            if (Log != null) Log(m);
        }

        static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }

        // ---------- native ----------

        const string Lib = "steam_api";

        [StructLayout(LayoutKind.Sequential)]
        struct CallbackMsg
        {
            public int User;
            public int Callback;
            public IntPtr Param;
            public int ParamSize;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr AccessorFn();

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32", CharSet = CharSet.Ansi, BestFitMapping = false)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int SteamAPI_InitFlat(IntPtr errMsg);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] static extern bool SteamAPI_Init();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_Shutdown();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int SteamAPI_GetHSteamPipe();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ManualDispatch_Init();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ManualDispatch_RunFrame(int pipe);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SteamAPI_ManualDispatch_GetNextCallback(int pipe, out CallbackMsg msg);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ManualDispatch_FreeLastCallback(int pipe);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SteamAPI_ManualDispatch_GetAPICallResult(int pipe, ulong call, IntPtr result, int size, int expected, [MarshalAs(UnmanagedType.I1)] out bool failed);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern ulong SteamAPI_ISteamUser_GetSteamID(IntPtr self);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr SteamAPI_ISteamFriends_GetPersonaName(IntPtr self);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog(IntPtr self, ulong lobby);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SteamAPI_ISteamFriends_SetRichPresence(IntPtr self, string key, string value);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ISteamFriends_ClearRichPresence(IntPtr self);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern ulong SteamAPI_ISteamMatchmaking_CreateLobby(IntPtr self, int type, int maxMembers);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern ulong SteamAPI_ISteamMatchmaking_JoinLobby(IntPtr self, ulong lobby);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void SteamAPI_ISteamMatchmaking_LeaveLobby(IntPtr self, ulong lobby);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern ulong SteamAPI_ISteamMatchmaking_GetLobbyOwner(IntPtr self, ulong lobby);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SteamAPI_ISteamMatchmaking_SetLobbyData(IntPtr self, ulong lobby, string key, string value);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SteamAPI_ISteamMatchmaking_SetLobbyJoinable(IntPtr self, ulong lobby, [MarshalAs(UnmanagedType.I1)] bool joinable);

        // ISteamNetworking (classic P2P): used by SteamP2PTransport.
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool SteamAPI_ISteamNetworking_SendP2PPacket(IntPtr self, ulong remote, byte[] data, uint size, int sendType, int channel);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool SteamAPI_ISteamNetworking_IsP2PPacketAvailable(IntPtr self, out uint size, int channel);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool SteamAPI_ISteamNetworking_ReadP2PPacket(IntPtr self, byte[] dest, uint destSize, out uint size, out ulong remote, int channel);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool SteamAPI_ISteamNetworking_AcceptP2PSessionWithUser(IntPtr self, ulong remote);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool SteamAPI_ISteamNetworking_CloseP2PSessionWithUser(IntPtr self, ulong remote);
    }
}
