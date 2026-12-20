using System.Collections.Generic;
using MultiEngine.Core;
using UnityEngine;

namespace MultiEngine.DreadOut
{
    /// <summary>
    /// Another player, drawn as a copy of the local Linda model with every script, collider, camera and sound removed,
    /// so it only shows pose and animation and cannot trigger the level's events.
    /// The copy belongs to the current level and is rebuilt after each level load.
    /// </summary>
    internal sealed class Proxy
    {
        readonly string _name;
        readonly byte _owner;
        GameObject _body;
        Animation _anim;
        readonly Dictionary<int, string> _clips = new Dictionary<int, string>();
        int _playing;
        bool _visible;

        public Proxy(string name, byte owner) { _name = name; _owner = owner; }

        public bool HasBody => _body != null;

        public bool Build(Linda local)
        {
            if (local == null || !local.Alive) return false;
            var src = local.Model;
            bool wasActive = src.activeSelf;
            src.SetActive(false); // the copy starts inactive, so none of its scripts wake up before they are removed
            try { _body = (GameObject)Object.Instantiate(src, src.transform.position, src.transform.rotation); }
            finally { src.SetActive(wasActive); }
            _body.name = "MultiEngine_Remote_" + _name;
            Strip(_body);
            _anim = _body.animation;
            _clips.Clear();
            if (_anim != null)
            {
                foreach (AnimationState s in _anim) _clips[(int)Hash.Fnv1a(s.name)] = s.name;
                _anim.playAutomatically = false;
            }
            _playing = 0;
            _body.SetActive(_visible);
            DreadOutPlugin.L.LogInfo("remote body for " + _name + " built (" + _clips.Count + " clips)");
            return true;
        }

        static void Strip(GameObject go)
        {
            foreach (var c in go.GetComponentsInChildren<MonoBehaviour>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Camera>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<AudioListener>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<AudioSource>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Rigidbody>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(c);
        }

        public void SetVisible(bool v)
        {
            _visible = v;
            if (_body != null && _body.activeSelf != v) _body.SetActive(v);
        }

        public void Apply(EntityState s)
        {
            if (_body == null) return;
            var tr = _body.transform;
            tr.position = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
            tr.rotation = new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W);
            if (_anim == null || !s.HasAnim || s.AnimStateHash == _playing) return;
            string clip;
            if (!_clips.TryGetValue(s.AnimStateHash, out clip)) return;
            _playing = s.AnimStateHash;
            _anim.CrossFade(clip, 0.2f);
        }

        public void DrawTag()
        {
            if (_body == null || !_visible) return;
            var cam = ViewCamera();
            if (cam == null) return;
            var sp = cam.WorldToScreenPoint(_body.transform.position + Vector3.up * 1.9f);
            if (sp.z <= 0) return;
            GUI.Label(new Rect(sp.x - 60, Screen.height - sp.y - 10, 120, 20), _name);
        }

        /// <summary>Camera.main needs the MainCamera tag, which not every DreadOut camera has: fall back to the deepest enabled camera.</summary>
        static Camera ViewCamera()
        {
            var cam = Camera.main;
            if (cam != null && cam.enabled) return cam;
            Camera best = null;
            foreach (var c in Camera.allCameras)
                if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
            return best;
        }

        public void DropBody()
        {
            if (_body != null) Object.Destroy(_body);
            _body = null;
            _anim = null;
        }

        public void Destroy() => DropBody();
    }
}
