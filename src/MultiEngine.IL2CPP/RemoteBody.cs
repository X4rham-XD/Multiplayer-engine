using System;
using System.Collections.Generic;
using MultiEngine.Core;
using UHFPS.Runtime;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// Real characters for remote players in The Gassal. The game has a full-body player model
    /// (GassalPlayerBodyConfig.bodyModel + its locomotion animator controller) that it shows headless to the local
    /// player. We spawn a full copy of that model for each remote player and drive its animator with the parameters
    /// the remote player's own body is using, so walking, crouching and turning match. Everything comes from the
    /// game already loaded in memory; no game files are shipped. Falls back to the capsule when the kit lacks it.
    /// </summary>
    internal static class RemoteBody
    {
        static GassalPlayerBodyConfig _config;
        static float _nextConfigSearch;
        static Animator _localAnim;
        static readonly List<(int hash, AnimatorControllerParameterType type)> LocalParams = new List<(int, AnimatorControllerParameterType)>();
        static bool _loggedParams;

        static readonly string[] SpeedNames = { "speed", "move", "velocity", "forward", "vertical", "locomotion" };

        sealed class Driver
        {
            public Animator Anim;
            public readonly Dictionary<int, AnimatorControllerParameterType> Types = new Dictionary<int, AnimatorControllerParameterType>();
            public readonly List<int> SpeedParams = new List<int>();
            public Vector3 LastPos;
            public bool HasLast;
            public float Speed;
            public Quaternion AnimFromRoot = Quaternion.identity; // the animator's rotation relative to the clone root
            public Vector3 AnimOffset;                            // the animator's position relative to the clone root
        }

        static readonly Dictionary<GameObject, Driver> Drivers = new Dictionary<GameObject, Driver>();

        // ---------- local side: what our own body's animator is doing ----------

        public static void ForgetLocal()
        {
            _localAnim = null;
            LocalParams.Clear();
        }

        public static void CaptureLocal(ref EntityState s)
        {
            try
            {
                if (_localAnim == null)
                {
                    LocalParams.Clear();
                    var body = UnityEngine.Object.FindObjectOfType<GassalPlayerBody>();
                    var anim = body != null ? body.Anim : null;
                    if (anim == null || anim.runtimeAnimatorController == null) return;
                    _localAnim = anim;
                    foreach (var p in anim.parameters)
                        if (p.type != AnimatorControllerParameterType.Trigger) LocalParams.Add((p.nameHash, p.type));
                    if (!_loggedParams)
                    {
                        _loggedParams = true;
                        var names = new List<string>();
                        foreach (var p in anim.parameters) names.Add(p.name + ":" + p.type);
                        MultiEngineIl2CppPlugin.L.LogInfo($"[body] local animator {anim.runtimeAnimatorController.name}, params: {string.Join(", ", names)}");
                    }
                }
                if (!_localAnim.isActiveAndEnabled) return;
                var arr = new AnimParam[LocalParams.Count];
                for (int i = 0; i < arr.Length; i++)
                {
                    var (h, t) = LocalParams[i];
                    float v = t == AnimatorControllerParameterType.Float ? _localAnim.GetFloat(h)
                            : t == AnimatorControllerParameterType.Int ? _localAnim.GetInteger(h)
                            : (_localAnim.GetBool(h) ? 1f : 0f);
                    arr[i] = new AnimParam(h, v);
                }
                // Send where our body actually is and which way it faces. The game turns the body on its own
                // (smoothed toward the walk direction, pushed back when looking down), which the camera yaw doesn't match.
                var bt = _localAnim.transform;
                var bp = bt.position;
                var by = Quaternion.Euler(0f, bt.eulerAngles.y, 0f);
                s.Position = new Vec3(bp.x, bp.y, bp.z);
                s.Rotation = new Quat(by.x, by.y, by.z, by.w);
                var st = _localAnim.GetCurrentAnimatorStateInfo(0);
                s.HasAnim = true;
                s.AnimParams = arr;
                s.AnimStateHash = st.fullPathHash;
                s.AnimNormalizedTime = st.normalizedTime;
            }
            catch (Exception)
            {
                _localAnim = null; // the body script changed or isn't in this scene: send transforms only
            }
        }

        // ---------- remote side ----------

        /// <summary>A full-body copy of the game's player model, or null if this game/scene doesn't have one.</summary>
        public static GameObject TrySpawn(string name)
        {
            try
            {
                var cfg = Config();
                if (cfg == null || cfg.bodyModel == null) return null;

                // Instantiate under an inactive parent so none of the model's scripts wake up before we switch them off
                var holder = new GameObject("MultiEngine_Holder");
                holder.SetActive(false);
                var go = UnityEngine.Object.Instantiate(cfg.bodyModel, holder.transform);
                go.name = name;
                foreach (var b in go.GetComponentsInChildren<Behaviour>(true))
                    if (b.TryCast<Animator>() == null) b.enabled = false;
                foreach (var c in go.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true)) { rb.isKinematic = true; rb.detectCollisions = false; }
                int layer = ProxyLook.VisibleLayer();
                foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
                foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                {
                    r.enabled = true;
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                    r.gameObject.SetActive(true);
                }

                var anim = go.GetComponentInChildren<Animator>(true);
                if (anim == null) anim = go.AddComponent<Animator>();
                if (cfg.controller != null) anim.runtimeAnimatorController = cfg.controller;
                anim.applyRootMotion = false;
                anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                anim.enabled = true;

                go.transform.SetParent(null, false);
                UnityEngine.Object.Destroy(holder);
                go.SetActive(true);

                var d = new Driver
                {
                    Anim = anim,
                    AnimFromRoot = Quaternion.Inverse(go.transform.rotation) * anim.transform.rotation,
                    AnimOffset = go.transform.InverseTransformPoint(anim.transform.position),
                };
                if (anim.runtimeAnimatorController != null)
                    foreach (var p in anim.parameters)
                    {
                        d.Types[p.nameHash] = p.type;
                        if (p.type == AnimatorControllerParameterType.Float)
                        {
                            var n = p.name.ToLowerInvariant();
                            foreach (var key in SpeedNames) if (n.Contains(key)) { d.SpeedParams.Add(p.nameHash); break; }
                        }
                    }
                Drivers[go] = d;
                MultiEngineIl2CppPlugin.L.LogInfo($"Remote player body: {cfg.bodyModel.name} with {(cfg.controller != null ? cfg.controller.name : "no controller")}");
                return go;
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogWarning("Remote player body unavailable, using capsule: " + e.Message);
                return null;
            }
        }

        public static bool IsBody(GameObject go) => go != null && Drivers.ContainsKey(go);

        public static void Forget(GameObject go) { if (go != null) Drivers.Remove(go); }

        public static void ForgetAll() => Drivers.Clear();

        /// <summary>Place the body (its pivot is at the feet) and play the remote player's animation.</summary>
        public static void Apply(GameObject go, in EntityState s)
        {
            if (!Drivers.TryGetValue(go, out var d) || d.Anim == null) return;
            var pos = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
            var q = new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W);
            var yaw = Quaternion.Euler(0f, q.eulerAngles.y, 0f);
            // pos/yaw describe the remote animator transform; place the clone root so its animator lands exactly there
            var rootRot = s.HasAnim ? yaw * Quaternion.Inverse(d.AnimFromRoot) : yaw;
            var rootPos = s.HasAnim ? pos - rootRot * d.AnimOffset : pos;
            go.transform.SetPositionAndRotation(rootPos, rootRot);

            float dt = Mathf.Max(Time.deltaTime, 1e-3f);
            if (d.HasLast)
            {
                var delta = pos - d.LastPos; delta.y = 0;
                d.Speed = Mathf.Lerp(d.Speed, delta.magnitude / dt, 0.2f);
            }
            d.LastPos = pos; d.HasLast = true;

            try
            {
                if (s.HasAnim && s.AnimParams != null && s.AnimParams.Length > 0)
                {
                    foreach (var p in s.AnimParams)
                    {
                        if (!d.Types.TryGetValue(p.Hash, out var type)) continue;
                        if (type == AnimatorControllerParameterType.Float) d.Anim.SetFloat(p.Hash, p.Value, 0.08f, dt);
                        else if (type == AnimatorControllerParameterType.Int) d.Anim.SetInteger(p.Hash, Mathf.RoundToInt(p.Value));
                        else if (type == AnimatorControllerParameterType.Bool) d.Anim.SetBool(p.Hash, p.Value > 0.5f);
                    }
                    // the body script may switch states directly instead of through parameters: follow the remote state
                    var cur = d.Anim.GetCurrentAnimatorStateInfo(0);
                    if (s.AnimStateHash != 0 && cur.fullPathHash != s.AnimStateHash && !d.Anim.IsInTransition(0) && d.Anim.HasState(0, s.AnimStateHash))
                        d.Anim.CrossFade(s.AnimStateHash, 0.15f, 0);
                }
                else
                {
                    foreach (var h in d.SpeedParams) d.Anim.SetFloat(h, d.Speed, 0.1f, dt); // no animator data: walk at the speed we see
                }
            }
            catch (Exception)
            {
                // animator API refused this controller; the body still moves and turns
            }
        }

        static GassalPlayerBodyConfig Config()
        {
            if (_config != null) return _config;
            if (Time.unscaledTime < _nextConfigSearch) return null;
            _nextConfigSearch = Time.unscaledTime + 2f;
            foreach (var c in Resources.FindObjectsOfTypeAll<GassalPlayerBodyConfig>())
                if (c != null && c.bodyModel != null) { _config = c; break; }
            return _config;
        }
    }
}
