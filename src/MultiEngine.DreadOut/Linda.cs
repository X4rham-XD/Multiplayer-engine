using MultiEngine.Core;
using UnityEngine;

namespace MultiEngine.DreadOut
{
    /// <summary>The local player: Linda_Script and its third-person model. Snapshots carry the model's world pose and the
    /// legacy animation clip that currently has the most weight, which is enough to replay her on another machine.</summary>
    internal sealed class Linda
    {
        public readonly Component Script;
        public readonly GameObject Model;
        readonly Animation _anim;

        Linda(Component script, GameObject model)
        {
            Script = script;
            Model = model;
            _anim = model.animation;
        }

        public bool Alive => Script != null && Model != null;

        public static Linda FindLocal()
        {
            var t = Game.LindaScript;
            if (t == null) return null;
            var script = Object.FindObjectOfType(t) as Component;
            if (script == null) return null;
            var model = Game.LindaModel(script);
            return model != null ? new Linda(script, model) : null;
        }

        public EntityState Capture()
        {
            var tr = Model.transform;
            var p = tr.position;
            var r = tr.rotation;
            var st = new EntityState { Position = new Vec3(p.x, p.y, p.z), Rotation = new Quat(r.x, r.y, r.z, r.w) };
            var top = TopClip(_anim);
            if (top != null)
            {
                st.HasAnim = true;
                st.AnimStateHash = (int)Hash.Fnv1a(top.name);
                st.AnimNormalizedTime = top.normalizedTime;
            }
            return st;
        }

        public static AnimationState TopClip(Animation anim)
        {
            if (anim == null) return null;
            AnimationState best = null;
            float w = 0f;
            foreach (AnimationState s in anim)
                if (s.enabled && s.weight > w) { best = s; w = s.weight; }
            return best;
        }
    }
}
