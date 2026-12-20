using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MultiEngine.Core;
using UHFPS.Runtime;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// Quest sync. Whenever the game adds, completes or discards an objective on one machine, the same call runs on
    /// the others, which also fires the game's own objective events (the story scripts hang off those). Hooks the
    /// four ObjectiveManager methods with Harmony; everything else in the game is untouched.
    /// </summary>
    internal static class ObjectiveSync
    {
        public const string Event = "uhfps.objective";
        public static readonly uint EventHash = Hash.Fnv1a(Event);
        const byte OpAdd = 1, OpAddSub = 2, OpComplete = 3, OpDiscard = 4;

        static NetSession _session;
        static bool _applying, _patched;
        static readonly NetWriter W = new NetWriter(128);
        /// <summary>Calls seen this level, replayed to a late joiner in order.</summary>
        static readonly List<byte[]> History = new List<byte[]>();
        /// <summary>Both games often run the same story trigger; don't apply a call we already made ourselves.</summary>
        static readonly HashSet<string> Seen = new HashSet<string>();

        public static void Install(Harmony h)
        {
            if (_patched) return;
            var t = typeof(ObjectiveManager);
            var sig = new[] { typeof(string), typeof(Il2CppStringArray) };
            int ok = 0;
            // one hook failing (a game update renaming a method) must not switch the other three off
            foreach (var (method, post) in new[]
            {
                (nameof(ObjectiveManager.AddObjective), nameof(AddPost)),
                (nameof(ObjectiveManager.AddSubObjective), nameof(AddSubPost)),
                (nameof(ObjectiveManager.CompleteObjective), nameof(CompletePost)),
                (nameof(ObjectiveManager.DiscardObjective), nameof(DiscardPost)),
            })
            {
                try
                {
                    h.Patch(AccessTools.Method(t, method, sig), postfix: new HarmonyMethod(typeof(ObjectiveSync), post));
                    ok++;
                }
                catch (Exception e)
                {
                    MultiEngineIl2CppPlugin.L.LogWarning($"Objective sync: could not hook {method}: {e.Message}");
                }
            }
            _patched = ok > 0;
            MultiEngineIl2CppPlugin.L.LogInfo(ok == 4 ? "Objective sync on" : $"Objective sync partly on ({ok}/4 hooks)");
        }

        public static void Attach(NetSession s) { _session = s; }
        public static void OnSceneChanged() { History.Clear(); Seen.Clear(); }

        // __0/__1 bind by position: the game names these parameters differently per method (key, objectiveKey, ...)
        static void AddPost(string __0, Il2CppStringArray __1) => Send(OpAdd, __0, __1);
        static void AddSubPost(string __0, Il2CppStringArray __1) => Send(OpAddSub, __0, __1);
        static void CompletePost(string __0, Il2CppStringArray __1) => Send(OpComplete, __0, __1);
        static void DiscardPost(string __0, Il2CppStringArray __1) => Send(OpDiscard, __0, __1);

        static void Send(byte op, string key, Il2CppStringArray subs)
        {
            if (_applying || string.IsNullOrEmpty(key)) return;
            try
            {
                W.Reset();
                W.WriteByte(op);
                W.WriteString(key);
                int n = subs?.Length ?? 0;
                W.WriteVarUInt((uint)n);
                for (int i = 0; i < n; i++) W.WriteString(subs[i]);
                var bytes = W.ToArray();
                if (!Seen.Add(Convert.ToBase64String(bytes))) return;
                History.Add(bytes);
                if (_session != null && _session.IsActive) _session.SendEvent(Event, 0, bytes);
                MultiEngineIl2CppPlugin.L.LogInfo($"Objective {OpName(op)} {key} [{n} sub]");
            }
            catch (Exception) { }
        }

        public static void Apply(byte[] payload)
        {
            if (payload == null || !Seen.Add(Convert.ToBase64String(payload))) return;
            var r = new NetReader(payload);
            byte op = r.ReadByte();
            string key = r.ReadString();
            int n = (int)r.ReadVarUInt();
            var subs = new string[n];
            for (int i = 0; i < n; i++) subs[i] = r.ReadString();
            var om = UnityEngine.Object.FindObjectOfType<ObjectiveManager>();
            if (om == null || string.IsNullOrEmpty(key)) return;
            _applying = true;
            try
            {
                var arr = new Il2CppStringArray(subs);
                switch (op)
                {
                    case OpAdd: om.AddObjective(key, arr); break;
                    case OpAddSub: om.AddSubObjective(key, arr); break;
                    case OpComplete: om.CompleteObjective(key, arr); break;
                    case OpDiscard: om.DiscardObjective(key, arr); break;
                }
                History.Add(payload);
                MultiEngineIl2CppPlugin.L.LogInfo($"Objective {OpName(op)} {key} from the other player");
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogWarning($"Objective {OpName(op)} {key} failed: {e.Message}");
            }
            finally { _applying = false; }
        }

        /// <summary>Host: replay this level's objective calls for someone who just arrived.</summary>
        public static void SendHistory(NetSession s)
        {
            foreach (var b in History) s.SendEvent(Event, 0, b);
        }

        static string OpName(byte op) => op switch { OpAdd => "added", OpAddSub => "sub added", OpComplete => "completed", _ => "discarded" };
    }
}
