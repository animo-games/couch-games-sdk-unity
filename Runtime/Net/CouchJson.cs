using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// The JSON the connection layer reads and writes, with no engine behind
    /// it. A value is a <see cref="Dictionary{TKey,TValue}"/> of string to
    /// value (an object; the session calls one a body), a
    /// <see cref="List{T}"/> of values, a string, a double, a bool, or null.
    /// Every number reads as a double, as in JavaScript, which the other side
    /// of every lobby relay is.
    /// </summary>
    public static class CouchJson
    {
        /// <summary>Parses <paramref name="text"/>; throws <see cref="FormatException"/> when it isn't JSON.</summary>
        public static object Parse(string text)
        {
            if (text == null) throw new FormatException("null text");
            var reader = new Reader(text);
            reader.SkipSpace();
            var value = reader.ReadValue(0);
            reader.SkipSpace();
            if (!reader.AtEnd) throw new FormatException("text after the value");
            return value;
        }

        /// <summary>Parses <paramref name="text"/>, or null when it isn't JSON.</summary>
        public static bool TryParse(string text, out object value)
        {
            try
            {
                value = Parse(text);
                return true;
            }
            catch (FormatException)
            {
                value = null;
                return false;
            }
        }

        /// <summary>The value as JSON text, as JavaScript's JSON.stringify writes it.</summary>
        public static string Stringify(object value)
        {
            var sb = new StringBuilder();
            Write(sb, value, 0);
            return sb.ToString();
        }

        /// <summary>A deep copy (a JSON round trip, without the text).</summary>
        public static object Copy(object value)
        {
            switch (value)
            {
                case IDictionary<string, object> map:
                    var outMap = new Dictionary<string, object>(map.Count);
                    foreach (var pair in map) outMap[pair.Key] = Copy(pair.Value);
                    return outMap;
                case IList<object> list:
                    var outList = new List<object>(list.Count);
                    foreach (var item in list) outList.Add(Copy(item));
                    return outList;
                default:
                    return Normalize(value);
            }
        }

        /// <summary>Bytes of the value's JSON, as UTF-8.</summary>
        public static int ByteSize(object value)
        {
            return Encoding.UTF8.GetByteCount(Stringify(value));
        }

        /// <summary>A finite number of any numeric type.</summary>
        public static bool IsNumber(object value)
        {
            switch (value)
            {
                case double d: return !double.IsNaN(d) && !double.IsInfinity(d);
                case float f: return !float.IsNaN(f) && !float.IsInfinity(f);
                case int _:
                case long _:
                case short _:
                case byte _:
                case uint _:
                case ulong _:
                case decimal _:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The number as a double; call only when <see cref="IsNumber"/> says it is one.</summary>
        public static double ToDouble(object value)
        {
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        /// <summary>The number, truncated toward zero, as JavaScript's Math.trunc.</summary>
        public static long Trunc(object value)
        {
            return (long)Math.Truncate(ToDouble(value));
        }

        /// <summary>An object, the shape a body has.</summary>
        public static bool IsObject(object value)
        {
            return value is IDictionary<string, object>;
        }

        /// <summary>
        /// Godot's truthiness, which the reference reads flags with: an empty
        /// object, array or string, zero and null are false.
        /// </summary>
        public static bool Truthy(object value)
        {
            switch (value)
            {
                case null: return false;
                case bool b: return b;
                case string s: return s.Length > 0;
                case IDictionary<string, object> map: return map.Count > 0;
                case IList<object> list: return list.Count > 0;
                default: return IsNumber(value) && ToDouble(value) != 0;
            }
        }

        private static object Normalize(object value)
        {
            if (value == null || value is string || value is bool || value is double) return value;
            if (IsNumber(value)) return ToDouble(value);
            return value;
        }

        // --- writing -------------------------------------------------------------

        private const int MaxDepth = 256;

        private static void Write(StringBuilder sb, object value, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("too deep");
            switch (value)
            {
                case null:
                    sb.Append("null");
                    return;
                case string s:
                    WriteString(sb, s);
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case IDictionary<string, object> map:
                    sb.Append('{');
                    var first = true;
                    foreach (var pair in map)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, pair.Key);
                        sb.Append(':');
                        Write(sb, pair.Value, depth + 1);
                    }
                    sb.Append('}');
                    return;
                case IList<object> list:
                    sb.Append('[');
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(sb, list[i], depth + 1);
                    }
                    sb.Append(']');
                    return;
            }
            if (IsNumber(value))
            {
                sb.Append(FormatNumber(ToDouble(value)));
                return;
            }
            if (value is float || value is double)
            {
                sb.Append("null"); // NaN and infinities, as JSON.stringify writes them
                return;
            }
            throw new FormatException($"not a JSON value: {value.GetType().Name}");
        }

        private static string FormatNumber(double d)
        {
            if (d == Math.Floor(d) && Math.Abs(d) < 1e21)
            {
                if (Math.Abs(d) < 9.2e18) return ((long)d).ToString(CultureInfo.InvariantCulture);
                return d.ToString("F0", CultureInfo.InvariantCulture);
            }
            var text = d.ToString("R", CultureInfo.InvariantCulture);
            // JavaScript writes 1e-7, .NET writes 1E-07.
            var e = text.IndexOf('E');
            if (e < 0) return text;
            var mantissa = text.Substring(0, e);
            var exponent = int.Parse(text.Substring(e + 1), CultureInfo.InvariantCulture);
            return mantissa + "e" + (exponent >= 0 ? "+" : "-") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // --- reading -------------------------------------------------------------

        private sealed class Reader
        {
            private readonly string text;
            private int at;

            public Reader(string text)
            {
                this.text = text;
            }

            public bool AtEnd => at >= text.Length;

            public void SkipSpace()
            {
                while (at < text.Length && (text[at] == ' ' || text[at] == '\t' || text[at] == '\n' || text[at] == '\r')) at++;
            }

            public object ReadValue(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("too deep");
                if (AtEnd) throw new FormatException("no value");
                var c = text[at];
                switch (c)
                {
                    case '{': return ReadObject(depth);
                    case '[': return ReadArray(depth);
                    case '"': return ReadString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                        throw new FormatException($"unexpected '{c}' at {at}");
                }
            }

            private void Expect(string word)
            {
                if (string.CompareOrdinal(text, at, word, 0, word.Length) != 0) throw new FormatException($"expected {word} at {at}");
                at += word.Length;
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                at++;
                var map = new Dictionary<string, object>();
                SkipSpace();
                if (!AtEnd && text[at] == '}')
                {
                    at++;
                    return map;
                }
                while (true)
                {
                    SkipSpace();
                    if (AtEnd || text[at] != '"') throw new FormatException($"expected a key at {at}");
                    var key = ReadString();
                    SkipSpace();
                    if (AtEnd || text[at] != ':') throw new FormatException($"expected ':' at {at}");
                    at++;
                    SkipSpace();
                    map[key] = ReadValue(depth + 1);
                    SkipSpace();
                    if (AtEnd) throw new FormatException("unterminated object");
                    if (text[at] == ',')
                    {
                        at++;
                        continue;
                    }
                    if (text[at] == '}')
                    {
                        at++;
                        return map;
                    }
                    throw new FormatException($"expected ',' or '}}' at {at}");
                }
            }

            private List<object> ReadArray(int depth)
            {
                at++;
                var list = new List<object>();
                SkipSpace();
                if (!AtEnd && text[at] == ']')
                {
                    at++;
                    return list;
                }
                while (true)
                {
                    SkipSpace();
                    list.Add(ReadValue(depth + 1));
                    SkipSpace();
                    if (AtEnd) throw new FormatException("unterminated array");
                    if (text[at] == ',')
                    {
                        at++;
                        continue;
                    }
                    if (text[at] == ']')
                    {
                        at++;
                        return list;
                    }
                    throw new FormatException($"expected ',' or ']' at {at}");
                }
            }

            private string ReadString()
            {
                at++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd) throw new FormatException("unterminated string");
                    var c = text[at++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw new FormatException("control character in a string");
                    if (c != '\\')
                    {
                        sb.Append(c);
                        continue;
                    }
                    if (AtEnd) throw new FormatException("unterminated escape");
                    var e = text[at++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (at + 4 > text.Length) throw new FormatException("short \\u escape");
                            if (!int.TryParse(text.Substring(at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) throw new FormatException("bad \\u escape");
                            sb.Append((char)code);
                            at += 4;
                            break;
                        default:
                            throw new FormatException($"bad escape \\{e}");
                    }
                }
            }

            private double ReadNumber()
            {
                var start = at;
                if (text[at] == '-') at++;
                if (AtEnd) throw new FormatException("bad number");
                if (text[at] == '0') at++;
                else if (text[at] >= '1' && text[at] <= '9') while (!AtEnd && char.IsDigit(text[at])) at++;
                else throw new FormatException("bad number");
                if (!AtEnd && text[at] == '.')
                {
                    at++;
                    if (AtEnd || !char.IsDigit(text[at])) throw new FormatException("bad fraction");
                    while (!AtEnd && char.IsDigit(text[at])) at++;
                }
                if (!AtEnd && (text[at] == 'e' || text[at] == 'E'))
                {
                    at++;
                    if (!AtEnd && (text[at] == '+' || text[at] == '-')) at++;
                    if (AtEnd || !char.IsDigit(text[at])) throw new FormatException("bad exponent");
                    while (!AtEnd && char.IsDigit(text[at])) at++;
                }
                return double.Parse(text.Substring(start, at - start), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }
    }
}
