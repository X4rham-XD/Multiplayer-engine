using System;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// Makes remote players visible. CreatePrimitive gives the built-in Standard material, which a URP/HDRP game
    /// does not draw (only its shadow pass runs, so players saw a shadow and no body). We use the game's own
    /// pipeline shader instead, or borrow a material from something already visible in the level.
    /// </summary>
    internal static class ProxyLook
    {
        static readonly string[] ShaderNames =
        {
            "Universal Render Pipeline/Lit", "Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit",
            "HDRP/Lit", "HDRP/Unlit", "Standard",
        };

        static readonly Color[] Colors =
        {
            new Color(0.95f, 0.55f, 0.15f), new Color(0.2f, 0.65f, 0.95f), new Color(0.55f, 0.9f, 0.3f), new Color(0.9f, 0.3f, 0.6f),
        };

        public static void Apply(GameObject proxy, byte ownerId)
        {
            var r = proxy.GetComponent<Renderer>();
            if (r == null) return;
            var mat = MakeMaterial(Colors[ownerId % Colors.Length]);
            if (mat != null) r.sharedMaterial = mat;
            r.enabled = true;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            proxy.layer = VisibleLayer();
        }

        static Material MakeMaterial(Color c)
        {
            foreach (var name in ShaderNames)
            {
                var sh = Shader.Find(name);
                if (sh == null || !sh.isSupported) continue;
                var m = new Material(sh);
                SetColor(m, c);
                MultiEngineIl2CppPlugin.L.LogInfo("Remote player look: shader " + name);
                return m;
            }
            // Shader.Find only sees shaders the build kept by name; a material already on screen is always drawable
            var borrowed = BorrowSceneRenderer();
            if (borrowed == null) return null;
            var copy = new Material(borrowed.sharedMaterial);
            SetColor(copy, c);
            MultiEngineIl2CppPlugin.L.LogInfo("Remote player look: borrowed shader " + copy.shader.name);
            return copy;
        }

        static void SetColor(Material m, Color c)
        {
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            if (m.HasProperty("_Color")) m.SetColor("_Color", c);
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", null);
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", null);
        }

        static Renderer BorrowSceneRenderer()
        {
            foreach (var mr in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
            {
                if (mr == null || !mr.isVisible || mr.sharedMaterial == null) continue;
                var sh = mr.sharedMaterial.shader;
                if (sh == null || !sh.isSupported) continue;
                var n = sh.name;
                if (n.Contains("Lit") || n.Contains("Standard")) return mr;
            }
            return null;
        }

        /// <summary>The layer of the world the player's camera draws, so the proxy isn't culled with first-person-only layers.</summary>
        internal static int VisibleLayer()
        {
            var cam = Camera.main;
            if (cam == null) return 0;
            int mask = cam.cullingMask;
            if ((mask & 1) != 0) return 0; // Default
            for (int i = 0; i < 32; i++) if ((mask & (1 << i)) != 0) return i;
            return 0;
        }

        /// <summary>Name tags over remote players. IMGUI only, so a stripped build just loses the tags.</summary>
        public static void DrawTag(Transform t, string name, float height)
        {
            var cam = Camera.main;
            if (cam == null || t == null || !t.gameObject.activeInHierarchy) return;
            var p = cam.WorldToScreenPoint(t.position + Vector3.up * height);
            if (p.z <= 0) return;
            GUI.Label(new Rect(p.x - 80, Screen.height - p.y - 20, 160, 20), name);
        }
    }
}
