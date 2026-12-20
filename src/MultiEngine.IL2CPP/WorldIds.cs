using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>
    /// Names level objects the same way on every machine: scene + hierarchy path + sibling index, hashed to 32 bits.
    /// Keys are taken when a scene first settles, before anyone has picked things up and shifted sibling indices.
    /// </summary>
    internal static class WorldIds
    {
        static readonly StringBuilder Sb = new StringBuilder(160);
        static readonly List<string> Parts = new List<string>(12);

        public static string PathOf(GameObject go)
        {
            Parts.Clear();
            for (var t = go.transform; t != null; t = t.parent) Parts.Add(t.name + "#" + t.GetSiblingIndex());
            Sb.Clear();
            Sb.Append(go.scene.name);
            for (int i = Parts.Count - 1; i >= 0; i--) Sb.Append('/').Append(Parts[i]);
            return Sb.ToString();
        }

        public static uint KeyOf(GameObject go) => Core.Hash.Fnv1a(PathOf(go));
    }
}
