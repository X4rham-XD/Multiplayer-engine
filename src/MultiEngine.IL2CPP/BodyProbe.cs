using System;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// One-off log of what the local player is made of (renderers, animators), so a real character model for remote
    /// players can be built from the game's own body instead of a capsule. Logs once per game run.
    /// </summary>
    internal static class BodyProbe
    {
        static bool _done;

        public static void LogOnce(Transform player)
        {
            if (_done || player == null) return;
            _done = true;
            try
            {
                var L = MultiEngineIl2CppPlugin.L;
                var root = player.root;
                L.LogInfo($"[body] root '{root.name}', player '{player.name}' layer {player.gameObject.layer}");
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    string extra = "";
                    var smr = r.TryCast<SkinnedMeshRenderer>();
                    if (smr != null) extra = $" skinned bones={smr.bones?.Length ?? 0} mesh={(smr.sharedMesh != null ? smr.sharedMesh.name : "-")}";
                    L.LogInfo($"[body] renderer {Path(r.transform, root)} {r.GetIl2CppType().Name} on={r.enabled} active={r.gameObject.activeInHierarchy} layer={r.gameObject.layer} shadows={r.shadowCastingMode}{extra}");
                }
                foreach (var a in root.GetComponentsInChildren<Animator>(true))
                    L.LogInfo($"[body] animator {Path(a.transform, root)} controller={(a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "-")} humanoid={a.isHuman} avatar={(a.avatar != null ? a.avatar.name : "-")}");
                var cam = Camera.main;
                if (cam != null) L.LogInfo($"[body] main camera '{cam.name}' cullingMask=0x{cam.cullingMask:X8}");
            }
            catch (Exception e)
            {
                MultiEngineIl2CppPlugin.L.LogWarning("[body] probe failed: " + e.Message);
            }
        }

        static string Path(Transform t, Transform root)
        {
            var p = t.name;
            for (var c = t.parent; c != null && c != root.parent; c = c.parent) p = c.name + "/" + p;
            return p;
        }
    }
}
