using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Minimal dependency-free JSON serializer and parser for .NET 3.5 (Unity 5.6 Mono).
    /// Objects serialize from List&lt;KeyValuePair&lt;string, object&gt;&gt; or IDictionary,
    /// and parse into Dictionary&lt;string, object&gt;. Arrays parse into List&lt;object&gt;.
    /// </summary>
    internal static class MiniJson
    {
        public static List<KeyValuePair<string, object>> NewObject()
        {
            return new List<KeyValuePair<string, object>>();
        }

        public static void Add(List<KeyValuePair<string, object>> obj, string key, object value)
        {
            obj.Add(new KeyValuePair<string, object>(key, value));
        }

        public static string Serialize(object value)
        {
            var sb = new StringBuilder(1024);
            Write(sb, value);
            return sb.ToString();
        }

        public static object Deserialize(string json)
        {
            if (json == null) return null;
            var parser = new Parser(json);
            object value = parser.ParseValue();
            parser.SkipWhitespace();
            if (!parser.IsAtEnd)
            {
                throw new FormatException("Trailing characters in JSON input.");
            }
            return value;
        }

        public static Dictionary<string, object> DeserializeObject(string json)
        {
            object parsed = Deserialize(json);
            var dict = parsed as Dictionary<string, object>;
            if (dict == null)
            {
                throw new FormatException("Expected JSON object at root.");
            }
            return dict;
        }

        public static string GetString(Dictionary<string, object> dict, string key, string defaultValue)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val is string)
            {
                return (string)val;
            }
            return defaultValue;
        }

        public static bool TryGetDouble(Dictionary<string, object> dict, string key, out double result)
        {
            result = 0.0;
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null)
            {
                return false;
            }
            if (val is double) { result = (double)val; return true; }
            if (val is long) { result = (long)val; return true; }
            if (val is int) { result = (int)val; return true; }
            if (val is float) { result = (float)val; return true; }
            return false;
        }

        public static bool TryGetInt(Dictionary<string, object> dict, string key, out int result)
        {
            result = 0;
            double d;
            if (!TryGetDouble(dict, key, out d)) return false;
            if (double.IsNaN(d) || double.IsInfinity(d) || d < int.MinValue || d > int.MaxValue) return false;
            int i = (int)d;
            if (Math.Abs(d - i) > 1e-9) return false;
            result = i;
            return true;
        }

        private static void Write(StringBuilder sb, object value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }
            if (value is string)
            {
                WriteString(sb, (string)value);
                return;
            }
            if (value is bool)
            {
                sb.Append((bool)value ? "true" : "false");
                return;
            }
            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f)) sb.Append("null");
                else sb.Append(f.ToString("G9", CultureInfo.InvariantCulture));
                return;
            }
            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("null");
                else sb.Append(d.ToString("G17", CultureInfo.InvariantCulture));
                return;
            }
            if (value is int || value is long || value is short || value is byte || value is uint || value is ulong)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            var orderedObj = value as List<KeyValuePair<string, object>>;
            if (orderedObj != null)
            {
                sb.Append('{');
                for (int i = 0; i < orderedObj.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(sb, orderedObj[i].Key);
                    sb.Append(':');
                    Write(sb, orderedObj[i].Value);
                }
                sb.Append('}');
                return;
            }

            var dict = value as IDictionary;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    sb.Append(':');
                    Write(sb, entry.Value);
                }
                sb.Append('}');
                return;
            }

            var list = value as IList;
            if (list != null)
            {
                sb.Append('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, list[i]);
                }
                sb.Append(']');
                return;
            }

            WriteString(sb, Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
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
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _pos;

            public Parser(string s)
            {
                _s = s;
                _pos = 0;
            }

            public bool IsAtEnd { get { return _pos >= _s.Length; } }

            public void SkipWhitespace()
            {
                while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++;
            }

            public object ParseValue()
            {
                SkipWhitespace();
                if (_pos >= _s.Length) throw new FormatException("Unexpected end of JSON.");
                char c = _s[_pos];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't') return ParseLiteral("true", true);
                if (c == 'f') return ParseLiteral("false", false);
                if (c == 'n') return ParseLiteral("null", null);
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                throw new FormatException("Unexpected JSON token '" + c + "' at position " + _pos);
            }

            private Dictionary<string, object> ParseObject()
            {
                _pos++; // '{'
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (_pos < _s.Length && _s[_pos] == '}')
                {
                    _pos++;
                    return dict;
                }
                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _s.Length || _s[_pos] != '"')
                        throw new FormatException("Expected property name string at position " + _pos);
                    string key = ParseString();
                    SkipWhitespace();
                    if (_pos >= _s.Length || _s[_pos] != ':')
                        throw new FormatException("Expected ':' after property name at position " + _pos);
                    _pos++;
                    object value = ParseValue();
                    dict[key] = value;
                    SkipWhitespace();
                    if (_pos >= _s.Length) throw new FormatException("Unterminated JSON object.");
                    if (_s[_pos] == '}') { _pos++; return dict; }
                    if (_s[_pos] != ',') throw new FormatException("Expected ',' or '}' at position " + _pos);
                    _pos++;
                }
            }

            private List<object> ParseArray()
            {
                _pos++; // '['
                var list = new List<object>();
                SkipWhitespace();
                if (_pos < _s.Length && _s[_pos] == ']')
                {
                    _pos++;
                    return list;
                }
                while (true)
                {
                    list.Add(ParseValue());
                    SkipWhitespace();
                    if (_pos >= _s.Length) throw new FormatException("Unterminated JSON array.");
                    if (_s[_pos] == ']') { _pos++; return list; }
                    if (_s[_pos] != ',') throw new FormatException("Expected ',' or ']' at position " + _pos);
                    _pos++;
                }
            }

            private string ParseString()
            {
                _pos++; // '"'
                var sb = new StringBuilder();
                while (_pos < _s.Length)
                {
                    char c = _s[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        if (_pos >= _s.Length) throw new FormatException("Unterminated escape sequence.");
                        char esc = _s[_pos++];
                        switch (esc)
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
                                if (_pos + 4 > _s.Length) throw new FormatException("Invalid unicode escape.");
                                string hex = _s.Substring(_pos, 4);
                                int code = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                                sb.Append((char)code);
                                _pos += 4;
                                break;
                            default:
                                throw new FormatException("Invalid escape character '\\" + esc + "'.");
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                throw new FormatException("Unterminated JSON string.");
            }

            private object ParseLiteral(string expected, object value)
            {
                if (_pos + expected.Length > _s.Length ||
                    string.CompareOrdinal(_s, _pos, expected, 0, expected.Length) != 0)
                {
                    throw new FormatException("Expected literal '" + expected + "' at position " + _pos);
                }
                _pos += expected.Length;
                return value;
            }

            private object ParseNumber()
            {
                int start = _pos;
                bool isFloat = false;
                if (_s[_pos] == '-') _pos++;
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                if (_pos < _s.Length && _s[_pos] == '.')
                {
                    isFloat = true;
                    _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
                {
                    isFloat = true;
                    _pos++;
                    if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-')) _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                string token = _s.Substring(start, _pos - start);
                if (!isFloat)
                {
                    long l;
                    if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                    {
                        return l;
                    }
                }
                double d;
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                {
                    return d;
                }
                throw new FormatException("Invalid JSON number '" + token + "'.");
            }
        }
    }
}
