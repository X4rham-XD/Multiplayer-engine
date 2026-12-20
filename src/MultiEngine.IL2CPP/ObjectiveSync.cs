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
            try
            {
                var t = typeof(ObjectiveManager);
                var sig = new[] { typeof(string), typeof(Il2CppStringArray) };
                h.Patch(AccessTools.Method(t, nameof(ObjectiveManager.AddObjective), sig), postfix: new HarmonyMethod(typeof(ObjectiveSync), nameof(AddPost)));
                h.Patch(AccessTools.Method(t, nameof(ObjectiveManager.AddSubObjective), sig), postfix: new HarmonyMethod(typeof(ObjectiveSync), nameof(AddSubPost)));
                h.Patch(AccessTools.Method(t, nameof(ObjectiveManager.CompleteObjective), sig), postfix: new HarmonyMethod(typeof(ObjectiveSync), nameof(CompletePost)));
                h.Patch(AccessTools.Method(t, nameof(ObjectiveManager.DiscardObjective), sig), postfix: new HarmonyMethod(typeof(ObjectiveSync), nameof(DiscardPost)));
                _patched = true;
                MultiEngineIl2CppPlugin.L.LogInfo("Objective sync on");
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogWarning("Objective sync off (could not hook ObjectiveManager): " + e.Message);
            }
        }

        public static void Attach(NetSession s) { _session = s; }
        public static void OnSceneChanged() { History.Clear(); Seen.Clear(); }

        static void AddPost(string objectiveKey, Il2CppStringArray subObjectives) => Send(OpAdd, objectiveKey, subObjectives);
        static void AddSubPost(string objectiveKey, Il2CppStringArray subObjectives) => Send(OpAddSub, objectiveKey, subObjectives);
        static void CompletePost(string objectiveKey, Il2CppStringArray subObjectives) => Send(OpComplete, objectiveKey, subObjectives);
        static void DiscardPost(string objectiveKey, Il2CppStringArray subObjectives) => Send(OpDiscard, objectiveKey, subObjectives);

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
