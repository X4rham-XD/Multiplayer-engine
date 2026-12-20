using System;
using System.Collections.Generic;
using MultiEngine.Core;
using UHFPS.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// Keeps moved and shown/hidden level objects the same for everyone: the trolley, a corpse carried onto it,
    /// dragged boxes, anything with physics or its own animator, and the story objects scripted sequences swap in.
    /// Authority rule: whichever player is nearest an object when it changes is the one moving it, and only that
    /// player sends it. That stops two copies of the same ambient animation from fighting over an object.
    /// </summary>
    internal static class MoverSync
    {
        public const string Event = "uhfps.mover";
        public static readonly uint EventHash = Hash.Fnv1a(Event);

        const float PosEps = 0.01f, RotDot = 0.9995f;
        const float QuietSeconds = 1.5f;     // after a remote update we don't claim the object back for this long
        const float MaxClaimDistance = 12f;  // objects changing far from every player are ambient: leave them alone
        const int MaxPerTick = 24;

        sealed class Mover
        {
            public uint Key;
            public Transform T;
            public Rigidbody Rb;
            public bool WasKinematic;
            public Vector3 Pos; public Quaternion Rot; public bool Active;
            public Vector3 StartPos; public Quaternion StartRot; public bool StartActive;
            public float RemoteUntil;
            public bool RemoteHeld;
        }

        static readonly Dictionary<uint, Mover> Movers = new Dictionary<uint, Mover>();
        static readonly List<Mover> Changed = new List<Mover>();
        static readonly NetWriter W = new NetWriter(1024);

        /// <summary>Filled by the plugin each frame: where the other players are.</summary>
        public static readonly List<Vector3> RemotePlayers = new List<Vector3>();

        public static void Clear() => Movers.Clear();

        public static void Scan(Transform localPlayer)
        {
            Movers.Clear();
            var seen = new HashSet<int>();
            void Track(Transform t)
            {
                if (t == null || !seen.Add(t.GetInstanceID())) return;
                if (localPlayer != null && (t == localPlayer || t.IsChildOf(localPlayer))) return;
                if (t.name.StartsWith("MultiEngine_")) return;
                if (t.GetComponentInParent<DynamicObject>(true) != null) return; // doors and drawers have their own sync
                var key = WorldIds.KeyOf(t.gameObject);
                if (Movers.ContainsKey(key)) return;
                var m = new Mover { Key = key, T = t, Rb = t.GetComponent<Rigidbody>() };
                m.Pos = m.StartPos = t.position; m.Rot = m.StartRot = t.rotation; m.Active = m.StartActive = t.gameObject.activeSelf;
                Movers[key] = m;
            }

            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>(true)) Track(rb.transform);
            foreach (var d in UnityEngine.Object.FindObjectsOfType<DraggableItem>(true)) Track(d.transform);
            // scripted story pieces: the body transfer onto the trolley, carried corpses, morgue slides
            foreach (var b in UnityEngine.Object.FindObjectsOfType<BodyTransferSequence>(true)) TrackTree(b.transform, Track);
            foreach (var b in UnityEngine.Object.FindObjectsOfType<GassalBodyCarry>(true)) { TrackTree(b.transform, Track); if (b.trolleyRb != null) TrackTree(b.trolleyRb.transform, Track); }
            foreach (var b in UnityEngine.Object.FindObjectsOfType<GassalMorgBodySlide>(true)) TrackTree(b.transform, Track);
            foreach (var a in UnityEngine.Object.FindObjectsOfType<Animator>(true))
            {
                // corpses and props with their own animator, but not every bone or every NPC limb
                if (a.GetComponentInParent<PlayerStateMachine>() != null) continue;
                Track(a.transform);
            }
            MultiEngineIl2CppPlugin.L.LogInfo($"Object sync: tracking {Movers.Count} movable objects in {SceneManager.GetActiveScene().name}");
        }

        // the root and its direct children (renderers and swap targets), not deep bone chains
        static void TrackTree(Transform root, Action<Transform> track)
        {
            track(root);
            for (int i = 0; i < root.childCount; i++)
            {
                var c = root.GetChild(i);
                track(c);
                for (int j = 0; j < c.childCount; j++)
                {
                    var g = c.GetChild(j);
                    if (g.GetComponent<Renderer>() != null || g.GetComponent<Rigidbody>() != null || g.childCount > 0) track(g);
                }
            }
        }

        public static void Tick(NetSession s, Vector3 localPos)
        {
            if (Movers.Count == 0) return;
            float now = Time.unscaledTime;
            Changed.Clear();
            foreach (var m in Movers.Values)
            {
                if (m.T == null) continue;
                if (m.RemoteHeld && now >= m.RemoteUntil) Release(m);
                var p = m.T.position; var q = m.T.rotation; bool act = m.T.gameObject.activeSelf;
                bool moved = (p - m.Pos).sqrMagnitude > PosEps * PosEps || Mathf.Abs(Quaternion.Dot(q, m.Rot)) < RotDot;
                if (!moved && act == m.Active) continue;
                m.Pos = p; m.Rot = q; m.Active = act;
                if (now < m.RemoteUntil) continue;          // still easing from the other player's update
                if (!WeAreNearest(p, localPos)) continue;   // the other player is closer: it's theirs
                Changed.Add(m);
            }
            for (int start = 0; start < Changed.Count; start += MaxPerTick) SendBatch(s, start, Math.Min(Changed.Count, start + MaxPerTick));
        }

        static bool WeAreNearest(Vector3 p, Vector3 localPos)
        {
            float mine = (p - localPos).sqrMagnitude;
            if (mine > MaxClaimDistance * MaxClaimDistance) return false;
            foreach (var r in RemotePlayers) if ((p - r).sqrMagnitude < mine) return false;
            return true;
        }

        static void SendBatch(NetSession s, int from, int to)
        {
            W.Reset();
            W.WriteVarUInt((uint)(to - from));
            for (int i = from; i < to; i++)
            {
                var m = Changed[i];
                W.WriteUInt(m.Key);
                W.WriteByte((byte)(m.Active ? 1 : 0));
                W.WriteVec3(new Vec3(m.Pos.x, m.Pos.y, m.Pos.z));
                W.WriteQuatCompressed(new Quat(m.Rot.x, m.Rot.y, m.Rot.z, m.Rot.w));
            }
            s.SendEvent(Event, 0, W.ToArray());
        }

        public static void Apply(byte[] payload)
        {
            if (payload == null) return;
            var r = new NetReader(payload);
            int n = (int)r.ReadVarUInt();
            float now = Time.unscaledTime;
            for (int i = 0; i < n; i++)
            {
                uint key = r.ReadUInt();
                bool active = r.ReadByte() != 0;
                var p = r.ReadVec3();
                var q = r.ReadQuatCompressed();
                if (!Movers.TryGetValue(key, out var m) || m.T == null) continue;
                var pos = new Vector3(p.X, p.Y, p.Z);
                var rot = new Quaternion(q.X, q.Y, q.Z, q.W);
                if (m.Rb != null && !m.RemoteHeld) { m.WasKinematic = m.Rb.isKinematic; m.Rb.isKinematic = true; } // don't let our physics fight theirs
                m.RemoteHeld = true;
                m.RemoteUntil = now + QuietSeconds;
                if (m.T.gameObject.activeSelf != active) m.T.gameObject.SetActive(active);
                m.T.SetPositionAndRotation(pos, rot);
                m.Pos = pos; m.Rot = rot; m.Active = active;
            }
        }

        static void Release(Mover m)
        {
            m.RemoteHeld = false;
            if (m.Rb != null) m.Rb.isKinematic = m.WasKinematic;
        }

        /// <summary>Host: everything that has moved or changed visibility since the level started, for a late joiner.</summary>
        public static void SendChanged(NetSession s)
        {
            Changed.Clear();
            foreach (var m in Movers.Values)
            {
                if (m.T == null) continue;
                if ((m.Pos - m.StartPos).sqrMagnitude > PosEps * PosEps || Mathf.Abs(Quaternion.Dot(m.Rot, m.StartRot)) < RotDot || m.Active != m.StartActive)
                    Changed.Add(m);
            }
            for (int start = 0; start < Changed.Count; start += MaxPerTick) SendBatch(s, start, Math.Min(Changed.Count, start + MaxPerTick));
            MultiEngineIl2CppPlugin.L.LogInfo($"Object sync: sent late joiner {Changed.Count} moved objects");
        }
    }
}
