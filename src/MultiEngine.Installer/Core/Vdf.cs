using System;
using System.Collections.Generic;
using System.Text;

namespace MultiEngine.Installer.Core
{
    /// <summary>Valve KeyValues text node (libraryfolders.vdf, appmanifest_*.acf).</summary>
    public sealed class VdfNode
    {
        public Dictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, VdfNode> Children { get; } = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase);

        public string Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
        public VdfNode Child(string key) => Children.TryGetValue(key, out var c) ? c : null;
    }

    public static class Vdf
    {
        public static VdfNode Parse(string text)
        {
            var root = new VdfNode();
            var stack = new Stack<VdfNode>();
            stack.Push(root);
            string pendingKey = null;
            int i = 0;

            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    continue;
                }
                if (c == '{')
                {
                    var child = new VdfNode();
                    stack.Peek().Children[pendingKey ?? string.Empty] = child;
                    stack.Push(child);
                    pendingKey = null;
                    i++;
                    continue;
                }
                if (c == '}')
                {
                    if (stack.Count > 1) stack.Pop();
                    pendingKey = null;
                    i++;
                    continue;
                }

                string token = c == '"' ? ReadQuoted(text, ref i) : ReadBare(text, ref i);
                if (pendingKey == null)
                {
                    pendingKey = token;
                }
                else
                {
                    stack.Peek().Values[pendingKey] = token;
                    pendingKey = null;
                }
            }
            return root;
        }

        private static string ReadQuoted(string text, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (i < text.Length && text[i] != '"')
            {
                if (text[i] == '\\' && i + 1 < text.Length)
                {
                    char n = text[i + 1];
                    sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n);
                    i += 2;
                    continue;
                }
                sb.Append(text[i++]);
            }
            i++;
            return sb.ToString();
        }

        private static string ReadBare(string text, ref int i)
        {
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}' && text[i] != '"') i++;
            return text.Substring(start, i - start);
        }
    }
}
