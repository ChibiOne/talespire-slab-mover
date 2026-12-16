// A small JSON reader and writer. Unity's JsonUtility, as it runs inside TaleSpire for a plugin's own types, wrote
// a board's ship index ({ships: [{pieces: [...]}]}) as "{}" and so lost every ship (seen 2026-12-16): nested
// lists of our classes come out empty. Everything the plugin saves or sends goes through here instead.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlabMover
{
    public static class Json
    {
        // ---- writing ----

        public static string Str(string s)
        {
            if (s == null) return "null";
            var b = new StringBuilder(s.Length + 2).Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default:
                        if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4"));
                        else b.Append(c);
                        break;
                }
            }
            return b.Append('"').ToString();
        }

        public static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);
        public static string Bool(bool v) => v ? "true" : "false";

        /// <summary>An object from name/value pairs whose values are already JSON.</summary>
        public static string Obj(params (string name, string json)[] fields)
        {
            var b = new StringBuilder("{");
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) b.Append(',');
                b.Append(Str(fields[i].name)).Append(':').Append(fields[i].json);
            }
            return b.Append('}').ToString();
        }

        public static string Arr(IEnumerable<string> items, string separator = ",")
        {
            var b = new StringBuilder("[");
            bool first = true;
            foreach (var item in items)
            {
                if (!first) b.Append(separator);
                b.Append(item);
                first = false;
            }
            return b.Append(']').ToString();
        }

        // ---- reading: objects become Dictionary<string, object>, arrays List<object>, numbers double ----

        // deeper than any file or command of ours; a parser that recursed without limit could be crashed (stack overflow,
        // which nothing can catch) by a request of nested brackets
        private const int MaxDepth = 32;

        public static object Parse(string text)
        {
            int at = 0;
            object value = Value(text, ref at, 0);
            Space(text, ref at);
            if (at != text.Length) throw new FormatException($"Unexpected text at {at}");
            return value;
        }

        private static void Space(string s, ref int at)
        {
            while (at < s.Length && char.IsWhiteSpace(s[at])) at++;
        }

        private static object Value(string s, ref int at, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("Nested too deep");
            Space(s, ref at);
            if (at >= s.Length) throw new FormatException("Unexpected end");
            char c = s[at];
            if (c == '{')
            {
                var obj = new Dictionary<string, object>();
                at++;
                Space(s, ref at);
                if (s[at] == '}') { at++; return obj; }
                while (true)
                {
                    Space(s, ref at);
                    string key = String(s, ref at);
                    Space(s, ref at);
                    Expect(s, ref at, ':');
                    obj[key] = Value(s, ref at, depth + 1);
                    Space(s, ref at);
                    if (s[at] == ',') { at++; continue; }
                    Expect(s, ref at, '}');
                    return obj;
                }
            }
            if (c == '[')
            {
                var list = new List<object>();
                at++;
                Space(s, ref at);
                if (s[at] == ']') { at++; return list; }
                while (true)
                {
                    list.Add(Value(s, ref at, depth + 1));
                    Space(s, ref at);
                    if (s[at] == ',') { at++; continue; }
                    Expect(s, ref at, ']');
                    return list;
                }
            }
            if (c == '"') return String(s, ref at);
            if (s.Length - at >= 4 && string.CompareOrdinal(s, at, "true", 0, 4) == 0) { at += 4; return true; }
            if (s.Length - at >= 5 && string.CompareOrdinal(s, at, "false", 0, 5) == 0) { at += 5; return false; }
            if (s.Length - at >= 4 && string.CompareOrdinal(s, at, "null", 0, 4) == 0) { at += 4; return null; }
            int start = at;
            while (at < s.Length && "+-0123456789.eE".IndexOf(s[at]) >= 0) at++;
            if (start == at) throw new FormatException($"Unexpected '{c}' at {at}");
            return double.Parse(s.Substring(start, at - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static void Expect(string s, ref int at, char c)
        {
            if (at >= s.Length || s[at] != c) throw new FormatException($"Expected '{c}' at {at}");
            at++;
        }

        private static string String(string s, ref int at)
        {
            Expect(s, ref at, '"');
            var b = new StringBuilder();
            while (true)
            {
                if (at >= s.Length) throw new FormatException("Unterminated string");
                char c = s[at++];
                if (c == '"') return b.ToString();
                if (c != '\\') { b.Append(c); continue; }
                char e = s[at++];
                switch (e)
                {
                    case 'n': b.Append('\n'); break;
                    case 'r': b.Append('\r'); break;
                    case 't': b.Append('\t'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u': b.Append((char)Convert.ToInt32(s.Substring(at, 4), 16)); at += 4; break;
                    default: b.Append(e); break;
                }
            }
        }

        // ---- reading helpers ----

        public static string GetStr(this Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out var v) ? v as string : null;
        public static double GetNum(this Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out var v) && v is double d ? d : 0;
        public static List<object> GetArr(this Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out var v) ? v as List<object> ?? new List<object>() : new List<object>();
    }
}
