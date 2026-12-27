using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace EasyCoop
{
    /// <summary>
    /// A small JSON value, reader and writer: enough for the phone protocol and the config, with no engine or package behind it.
    /// Missing keys read as Json.Null, so a.Get("b").Get("c").Str() never throws.
    /// </summary>
    public sealed class Json
    {
        public static readonly Json Null = new Json(null);
        const int MaxDepth = 32;
        readonly object value;

        Json(object value) { this.value = value; }

        public static Json Object() => new Json(new Dictionary<string, Json>());
        public static Json Array() => new Json(new List<Json>());
        public static implicit operator Json(string v) => v == null ? Null : new Json(v);
        public static implicit operator Json(double v) => new Json(v);
        public static implicit operator Json(int v) => new Json((double)v);
        public static implicit operator Json(bool v) => new Json(v);

        public bool IsNull => value == null;
        public bool IsObject => value is Dictionary<string, Json>;
        public bool IsArray => value is List<Json>;

        public Json Set(string key, Json v) { ((Dictionary<string, Json>)value)[key] = v ?? Null; return this; }
        public Json Add(Json v) { ((List<Json>)value).Add(v ?? Null); return this; }
        public Json Get(string key) => value is Dictionary<string, Json> d && d.TryGetValue(key, out var v) ? v : Null;
        public IReadOnlyList<Json> Items => value as List<Json> ?? (IReadOnlyList<Json>)System.Array.Empty<Json>();
        public IEnumerable<KeyValuePair<string, Json>> Pairs =>
            value as Dictionary<string, Json> ?? (IEnumerable<KeyValuePair<string, Json>>)System.Array.Empty<KeyValuePair<string, Json>>();

        public string Str(string fallback = "") => value as string ?? fallback;
        public bool Bool(bool fallback = false) => value is bool b ? b : fallback;
        public double Num(double fallback = 0) => value is double d ? d : fallback;

        public int Int(int fallback = 0)
        {
            if (!(value is double d) || double.IsNaN(d)) return fallback;
            return d >= int.MaxValue ? int.MaxValue : d <= int.MinValue ? int.MinValue : (int)d;
        }

        // ---------- Writing ----------

        public override string ToString()
        {
            var b = new StringBuilder(128);
            Write(b);
            return b.ToString();
        }

        void Write(StringBuilder b)
        {
            switch (value)
            {
                case null: b.Append("null"); break;
                case bool v: b.Append(v ? "true" : "false"); break;
                case string v: Quote(b, v); break;
                case double v:
                    b.Append(double.IsNaN(v) || double.IsInfinity(v) ? "0" : v.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case List<Json> list:
                    b.Append('[');
                    for (int i = 0; i < list.Count; i++) { if (i > 0) b.Append(','); list[i].Write(b); }
                    b.Append(']');
                    break;
                case Dictionary<string, Json> map:
                    b.Append('{');
                    bool first = true;
                    foreach (var p in map)
                    {
                        if (!first) b.Append(',');
                        first = false;
                        Quote(b, p.Key);
                        b.Append(':');
                        p.Value.Write(b);
                    }
                    b.Append('}');
                    break;
            }
        }

        static void Quote(StringBuilder b, string text)
        {
            b.Append('"');
            foreach (char c in text)
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < ' ' || c == '\u2028' || c == '\u2029') b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            }
            b.Append('"');
        }

        // ---------- Reading ----------

        /// <summary>Throws FormatException on anything that isn't JSON.</summary>
        public static Json Parse(string text)
        {
            int at = 0;
            if (text.Length > 0 && text[0] == '\uFEFF') at = 1;
            var v = Read(text, ref at, 0);
            Space(text, ref at);
            if (at != text.Length) throw new FormatException("JSON: something after the end at " + at);
            return v;
        }

        public static bool TryParse(string text, out Json v)
        {
            try { v = Parse(text); return true; }
            catch (FormatException) { v = Null; return false; }
        }

        static void Space(string s, ref int at)
        {
            while (at < s.Length && (s[at] == ' ' || s[at] == '\n' || s[at] == '\r' || s[at] == '\t')) at++;
        }

        static char Peek(string s, int at) => at < s.Length ? s[at] : throw new FormatException("JSON: ends early");

        static void Expect(string s, ref int at, string word)
        {
            if (string.CompareOrdinal(s, at, word, 0, word.Length) != 0) throw new FormatException("JSON: unexpected text at " + at);
            at += word.Length;
        }

        static Json Read(string s, ref int at, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("JSON: too deep");
            Space(s, ref at);
            char c = Peek(s, at);
            switch (c)
            {
                case '{':
                {
                    var o = Object();
                    at++;
                    Space(s, ref at);
                    if (Peek(s, at) == '}') { at++; return o; }
                    while (true)
                    {
                        Space(s, ref at);
                        string key = ReadString(s, ref at);
                        Space(s, ref at);
                        Expect(s, ref at, ":");
                        o.Set(key, Read(s, ref at, depth + 1));
                        Space(s, ref at);
                        if (Peek(s, at) == ',') { at++; continue; }
                        Expect(s, ref at, "}");
                        return o;
                    }
                }
                case '[':
                {
                    var a = Array();
                    at++;
                    Space(s, ref at);
                    if (Peek(s, at) == ']') { at++; return a; }
                    while (true)
                    {
                        a.Add(Read(s, ref at, depth + 1));
                        Space(s, ref at);
                        if (Peek(s, at) == ',') { at++; continue; }
                        Expect(s, ref at, "]");
                        return a;
                    }
                }
                case '"': return ReadString(s, ref at);
                case 't': Expect(s, ref at, "true"); return true;
                case 'f': Expect(s, ref at, "false"); return false;
                case 'n': Expect(s, ref at, "null"); return Null;
                default:
                {
                    int from = at;
                    while (at < s.Length && (char.IsDigit(s[at]) || s[at] == '-' || s[at] == '+' || s[at] == '.' || s[at] == 'e' || s[at] == 'E')) at++;
                    if (at == from || !double.TryParse(s.Substring(from, at - from), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        throw new FormatException("JSON: unexpected text at " + from);
                    return d;
                }
            }
        }

        static string ReadString(string s, ref int at)
        {
            Expect(s, ref at, "\"");
            var b = new StringBuilder();
            while (true)
            {
                char c = Peek(s, at++);
                if (c == '"') return b.ToString();
                if (c != '\\') { b.Append(c); continue; }
                c = Peek(s, at++);
                switch (c)
                {
                    case 'n': b.Append('\n'); break;
                    case 't': b.Append('\t'); break;
                    case 'r': b.Append('\r'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u':
                        if (at + 4 > s.Length || !int.TryParse(s.Substring(at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                            throw new FormatException("JSON: bad \\u at " + at);
                        b.Append((char)code);
                        at += 4;
                        break;
                    case '"': case '\\': case '/': b.Append(c); break;
                    default: throw new FormatException("JSON: bad escape at " + at);
                }
            }
        }
    }
}
