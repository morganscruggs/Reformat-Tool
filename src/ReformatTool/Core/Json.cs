using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ReformatTool.Core
{
    /// <summary>A JSON object that keeps its keys in the order they were added (for readable output).</summary>
    public sealed class JsonObject : List<KeyValuePair<string, object>>
    {
        public void Add(string key, object value) => Add(new KeyValuePair<string, object>(key, value));
    }

    /// <summary>
    /// Small JSON helper built on what ships with .NET Framework (no extra DLLs).
    /// Reading allows // and /* */ comments and trailing commas, so module files can be annotated.
    /// </summary>
    public static class Json
    {
        public static object Parse(string text)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
            return serializer.DeserializeObject(Clean(text));
        }

        /// <summary>Removes a BOM, comments and trailing commas (anything outside of strings).</summary>
        public static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text[0] == '﻿') text = text.Substring(1);

            var noComments = new StringBuilder(text.Length);
            bool inString = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    noComments.Append(c);
                    if (c == '\\' && i + 1 < text.Length) { noComments.Append(text[++i]); }
                    else if (c == '"') { inString = false; }
                    continue;
                }
                if (c == '"') { inString = true; noComments.Append(c); continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    noComments.Append('\n');
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;
                    noComments.Append(' ');
                    continue;
                }
                noComments.Append(c);
            }

            var source = noComments.ToString();
            var result = new StringBuilder(source.Length);
            inString = false;
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                if (inString)
                {
                    result.Append(c);
                    if (c == '\\' && i + 1 < source.Length) { result.Append(source[++i]); }
                    else if (c == '"') { inString = false; }
                    continue;
                }
                if (c == '"') { inString = true; result.Append(c); continue; }
                if (c == ',')
                {
                    int j = i + 1;
                    while (j < source.Length && char.IsWhiteSpace(source[j])) j++;
                    if (j < source.Length && (source[j] == '}' || source[j] == ']')) continue; // trailing comma
                }
                result.Append(c);
            }
            return result.ToString();
        }

        public static string Write(object value)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value, 0);
            sb.AppendLine();
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object value, int indent)
        {
            switch (value)
            {
                case null: sb.Append("null"); break;
                case string s: WriteString(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int _:
                case long _:
                case short _:
                case byte _:
                case uint _:
                case ulong _:
                case decimal _:
                    sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case float f: sb.Append(f.ToString("R", CultureInfo.InvariantCulture)); break;
                case JsonObject obj: WriteObject(sb, obj, indent); break;
                case IDictionary<string, object> dict: WriteObject(sb, dict, indent); break;
                case IEnumerable list: WriteArray(sb, list.Cast<object>().ToList(), indent); break;
                default: WriteString(sb, value.ToString()); break;
            }
        }

        private static void WriteObject(StringBuilder sb, IEnumerable<KeyValuePair<string, object>> pairs, int indent)
        {
            var items = pairs.ToList();
            if (items.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{').AppendLine();
            for (int i = 0; i < items.Count; i++)
            {
                sb.Append(' ', (indent + 1) * 2);
                WriteString(sb, items[i].Key);
                sb.Append(": ");
                WriteValue(sb, items[i].Value, indent + 1);
                if (i < items.Count - 1) sb.Append(',');
                sb.AppendLine();
            }
            sb.Append(' ', indent * 2).Append('}');
        }

        private static void WriteArray(StringBuilder sb, List<object> items, int indent)
        {
            if (items.Count == 0) { sb.Append("[]"); return; }
            bool simple = items.All(x => x == null || x is string || x is ValueType);
            if (simple)
            {
                sb.Append('[');
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    WriteValue(sb, items[i], indent);
                }
                sb.Append(']');
                return;
            }
            sb.Append('[').AppendLine();
            for (int i = 0; i < items.Count; i++)
            {
                sb.Append(' ', (indent + 1) * 2);
                WriteValue(sb, items[i], indent + 1);
                if (i < items.Count - 1) sb.Append(',');
                sb.AppendLine();
            }
            sb.Append(' ', indent * 2).Append(']');
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    /// <summary>Case-insensitive helpers for reading parsed JSON objects.</summary>
    public static class JsonRead
    {
        public static Dictionary<string, object> Object(object value, string what)
        {
            if (!(value is IDictionary<string, object> dict))
                throw new FormatException($"{what} must be a JSON object {{ ... }}.");
            return new Dictionary<string, object>(dict, StringComparer.OrdinalIgnoreCase);
        }

        public static string Str(this Dictionary<string, object> d, string key)
        {
            return d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        }

        /// <summary>Accepts either a single string or an array of strings.</summary>
        public static List<string> StrList(this Dictionary<string, object> d, string key)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return new List<string>();
            if (v is string s) return new List<string> { s };
            if (v is IEnumerable e) return e.Cast<object>().Where(x => x != null).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList();
            throw new FormatException($"'{key}' must be a string or a list of strings.");
        }

        public static List<object> List(this Dictionary<string, object> d, string key)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return new List<object>();
            if (v is IEnumerable e && !(v is string) && !(v is IDictionary<string, object>)) return e.Cast<object>().ToList();
            throw new FormatException($"'{key}' must be a list [ ... ].");
        }
    }
}
