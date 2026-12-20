using System;
using System.Collections.Generic;
using MultiEngine.Core;
using UnityEngine;

namespace MultiEngine.BepInEx
{
    public static class UnityConvert
    {
        public static Vec3 ToNet(this Vector3 v) => new Vec3(v.x, v.y, v.z);
        public static Vector3 ToUnity(this Vec3 v) => new Vector3(v.X, v.Y, v.Z);
        public static Quat ToNet(this Quaternion q) => new Quat(q.x, q.y, q.z, q.w);
        public static Quaternion ToUnity(this Quat q) => new Quaternion(q.X, q.Y, q.Z, q.W);
    }

    /// <summary>Name-keyed event registry on top of <see cref="NetSession.SendEvent"/>.</summary>
    public sealed class NetEvents
    {
        readonly Dictionary<uint, List<Action<GameEvent>>> _handlers = new Dictionary<uint, List<Action<GameEvent>>>();
        NetSession _session;

        internal void Bind(NetSession s) => _session = s;

        public void On(string name, Action<GameEvent> handler)
        {
            uint h = Hash.Fnv1a(name);
            if (!_handlers.TryGetValue(h, out var list)) _handlers[h] = list = new List<Action<GameEvent>>();
            list.Add(handler);
        }

        public void Send(string name, uint targetNetId = 0, byte[] payload = null) => _session?.SendEvent(name, targetNetId, payload);

        /// <summary>
        /// True while a handler is applying a remote event. Harmony patches check this so that replaying
        /// a peer's "door opened" does not broadcast it again.
        /// </summary>
        public bool IsApplyingRemote { get; private set; }

        internal void Dispatch(GameEvent ev)
        {
            if (!_handlers.TryGetValue(ev.NameHash, out var list)) return;
            IsApplyingRemote = true;
            try
            {
                foreach (var h in list)
                {
                    try { h(ev); }
                    catch (Exception e) { MultiEnginePlugin.Log.LogError($"event handler failed: {e}"); }
                }
            }
            finally { IsApplyingRemote = false; }
        }

        internal void Clear() => _handlers.Clear();
    }

    /// <summary>Reads and writes Animator state for replication.</summary>
    public sealed class AnimatorSync
    {
        readonly Animator _anim;
        readonly AnimatorControllerParameter[] _params;

        public AnimatorSync(Animator anim)
        {
            _anim = anim;
            var all = anim.parameters;
            var keep = new List<AnimatorControllerParameter>(all.Length);
            foreach (var p in all)
                if (p.type != AnimatorControllerParameterType.Trigger && !anim.IsParameterControlledByCurve(p.nameHash))
                    keep.Add(p);
            _params = keep.ToArray();
        }

        public void Capture(ref EntityState s)
        {
            if (_anim == null || !_anim.isActiveAndEnabled || _anim.runtimeAnimatorController == null) return;
            var info = _anim.GetCurrentAnimatorStateInfo(0);
            s.HasAnim = true;
            s.AnimStateHash = info.fullPathHash;
            s.AnimNormalizedTime = info.normalizedTime;
            if (s.AnimParams == null || s.AnimParams.Length != _params.Length) s.AnimParams = new AnimParam[_params.Length];
            for (int i = 0; i < _params.Length; i++)
            {
                var p = _params[i];
                float v = p.type switch
                {
                    AnimatorControllerParameterType.Float => _anim.GetFloat(p.nameHash),
                    AnimatorControllerParameterType.Int => _anim.GetInteger(p.nameHash),
                    AnimatorControllerParameterType.Bool => _anim.GetBool(p.nameHash) ? 1f : 0f,
                    _ => 0f,
                };
                s.AnimParams[i] = new AnimParam(p.nameHash, v);
            }
        }

        int _lastAppliedState;

        public void Apply(in EntityState s)
        {
            if (!s.HasAnim || _anim == null || !_anim.isActiveAndEnabled) return;
            if (s.AnimParams != null)
            {
                foreach (var ap in s.AnimParams)
                {
                    foreach (var p in _params)
                    {
                        if (p.nameHash != ap.Hash) continue;
                        switch (p.type)
                        {
                            case AnimatorControllerParameterType.Float: _anim.SetFloat(ap.Hash, ap.Value); break;
                            case AnimatorControllerParameterType.Int: _anim.SetInteger(ap.Hash, Mathf.RoundToInt(ap.Value)); break;
                            case AnimatorControllerParameterType.Bool: _anim.SetBool(ap.Hash, ap.Value > 0.5f); break;
                        }
                        break;
                    }
                }
            }
            if (s.AnimStateHash != _lastAppliedState && _anim.HasState(0, s.AnimStateHash))
            {
                _anim.CrossFadeInFixedTime(s.AnimStateHash, 0.15f, 0);
                _lastAppliedState = s.AnimStateHash;
            }
        }
    }

    public static class ProxyFactory
    {
        /// <summary>
        /// Duplicate the local player's look without its behaviour: every MonoBehaviour, collider, rigidbody,
        /// camera and audio listener is stripped so the clone cannot read input or steal the camera.
        /// </summary>
        public static GameObject CloneVisual(Transform template, string name)
        {
            if (template == null) return null;
            bool wasActive = template.gameObject.activeSelf;
            template.gameObject.SetActive(false); // clone inactive so no Awake/OnEnable runs on game scripts
            GameObject clone;
            try { clone = UnityEngine.Object.Instantiate(template.gameObject); }
            finally { template.gameObject.SetActive(wasActive); }
            clone.name = name;

            foreach (var c in clone.GetComponentsInChildren<Component>(true))
            {
                if (c == null || c is Transform || c is Renderer || c is MeshFilter || c is Animator) continue;
                UnityEngine.Object.DestroyImmediate(c);
            }
            bool hasRenderer = clone.GetComponentInChildren<Renderer>(true) != null;
            if (!hasRenderer)
            {
                UnityEngine.Object.Destroy(clone);
                return null; // first-person games often have no player body; caller falls back to a capsule
            }
            clone.SetActive(true);
            UnityEngine.Object.DontDestroyOnLoad(clone);
            return clone;
        }

        public static GameObject Capsule(string label)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "MultiEngine_Remote_" + label;
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            UnityEngine.Object.DontDestroyOnLoad(go);
            return go;
        }
    }
}
