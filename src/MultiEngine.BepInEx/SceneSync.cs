using System.Collections.Generic;
using System.Text;
using MultiEngine.Core;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;

namespace MultiEngine.BepInEx
{
    /// <summary>
    /// Names objects that already exist in a level (doors, enemies placed by the designer) the same way on every machine:
    /// scene name + hierarchy path + sibling index. Both players load the same level, so the path is the shared id.
    /// </summary>
    public static class WorldIds
    {
        public const string ScenePrefix = "scene:";
        static readonly Dictionary<string, GameObject> Cache = new Dictionary<string, GameObject>();
        static readonly StringBuilder Sb = new StringBuilder(128);

        public static string PathOf(Component c) => PathOf(c.gameObject);

        public static string PathOf(GameObject go)
        {
            Sb.Clear();
            var t = go.transform;
            var parts = new List<string>(8);
            while (t != null)
            {
                parts.Add(t.name + "#" + t.GetSiblingIndex());
                t = t.parent;
            }
            Sb.Append(go.scene.name);
            for (int i = parts.Count - 1; i >= 0; i--) Sb.Append('/').Append(parts[i]);
            return Sb.ToString();
        }

        public static GameObject Find(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (path.StartsWith(ScenePrefix)) path = path.Substring(ScenePrefix.Length);
            if (Cache.TryGetValue(path, out var hit) && hit != null) return hit;

            var segs = path.Split('/');
            if (segs.Length < 2) return null;
            var scene = SceneManager.GetSceneByName(segs[0]);
            if (!scene.IsValid() || !scene.isLoaded) return null;

            Transform cur = null;
            foreach (var root in scene.GetRootGameObjects())
                if (Matches(root.transform, segs[1])) { cur = root.transform; break; }
            for (int i = 2; cur != null && i < segs.Length; i++)
            {
                Transform next = null;
                for (int c = 0; c < cur.childCount; c++)
                    if (Matches(cur.GetChild(c), segs[i])) { next = cur.GetChild(c); break; }
                cur = next;
            }
            if (cur == null) return null;
            Cache[path] = cur.gameObject;
            return cur.gameObject;
        }

        static bool Matches(Transform t, string seg)
        {
            int hash = seg.LastIndexOf('#');
            if (hash < 0) return t.name == seg;
            return t.name == seg.Substring(0, hash) && int.TryParse(seg.Substring(hash + 1), out int idx) && t.GetSiblingIndex() == idx;
        }

        public static byte[] Payload(Component c) => Encoding.UTF8.GetBytes(PathOf(c));
        public static GameObject FromPayload(byte[] payload) => payload == null ? null : Find(Encoding.UTF8.GetString(payload));

        public static void ClearCache() => Cache.Clear();
    }

    /// <summary>
    /// Host side: streams the transforms (and animators) of level objects the host simulates, such as enemies.
    /// Client side: the plugin binds those streams to the client's own copy of each object and turns off its local
    /// AI movement, so every player sees the one monster the host is running.
    /// </summary>
    public sealed class SceneReplicator
    {
        sealed class Tracked
        {
            public Component Target;
            public NetEntity Entity;
            public AnimatorSync Anim;
        }

        readonly List<Tracked> _tracked = new List<Tracked>();
        readonly HashSet<Component> _known = new HashSet<Component>();

        /// <summary>Host only. Safe to call every frame; already-tracked objects are ignored.</summary>
        public void Track(NetSession s, Component target, bool syncAnimator = true)
        {
            if (!s.IsHost || target == null || _known.Contains(target)) return;
            var anim = syncAnimator ? target.GetComponentInChildren<Animator>() : null;
            var t = new Tracked { Target = target, Anim = anim != null ? new AnimatorSync(anim) : null };
            t.Entity = s.SpawnLocal(WorldIds.ScenePrefix + WorldIds.PathOf(target), Capture(t));
            _tracked.Add(t);
            _known.Add(target);
        }

        public void Tick(NetSession s)
        {
            if (!s.IsHost) return;
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                var t = _tracked[i];
                if (t.Target == null) // destroyed or scene unloaded
                {
                    s.DespawnLocal(t.Entity.NetId);
                    _tracked.RemoveAt(i);
                    continue;
                }
                s.SetState(t.Entity.NetId, Capture(t));
            }
            _known.RemoveWhere(c => c == null);
        }

        public void Clear()
        {
            _tracked.Clear();
            _known.Clear();
        }

        static EntityState Capture(Tracked t)
        {
            var tr = t.Target.transform;
            var s = new EntityState { Position = tr.position.ToNet(), Rotation = tr.rotation.ToNet() };
            t.Anim?.Capture(ref s);
            return s;
        }

        /// <summary>Client side: hand a host-driven level object over to replication.</summary>
        public static GameObject BindClientProxy(NetEntity e)
        {
            var go = WorldIds.Find(e.PrefabKey);
            if (go == null)
            {
                MultiEnginePlugin.Log.LogWarning($"host object {e.PrefabKey} not found in this client's level");
                return null;
            }
            var agent = go.GetComponent<NavMeshAgent>();
            if (agent != null) agent.enabled = false;
            var rb = go.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = true;
            return go;
        }
    }
}
