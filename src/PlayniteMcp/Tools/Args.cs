using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>Typed access to tool arguments; invalid values become tool errors the model can read.</summary>
    public static class Args
    {
        public static string String(JObject args, string name)
        {
            var token = Get(args, name);
            if (token == null)
            {
                return null;
            }

            if (token.Type != JTokenType.String)
            {
                throw new McpToolException($"'{name}' must be a string.");
            }

            var value = token.Value<string>().Trim();
            return value.Length == 0 ? null : value;
        }

        public static bool? Bool(JObject args, string name)
        {
            var token = Get(args, name);
            if (token == null)
            {
                return null;
            }

            if (token.Type != JTokenType.Boolean)
            {
                throw new McpToolException($"'{name}' must be true or false.");
            }

            return token.Value<bool>();
        }

        public static double? Number(JObject args, string name)
        {
            var token = Get(args, name);
            if (token == null)
            {
                return null;
            }

            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
            {
                throw new McpToolException($"'{name}' must be a number.");
            }

            // Integers wider than 64 bits are parsed as BigInteger, which Value<double>() cannot convert.
            if (((JValue)token).Value is System.Numerics.BigInteger big)
            {
                return (double)big;
            }

            var number = token.Value<double>();
            if (double.IsNaN(number) || double.IsInfinity(number))
            {
                // Newtonsoft accepts NaN and Infinity literals; as a filter they would silently match nothing.
                throw new McpToolException($"'{name}' must be a finite number.");
            }

            return number;
        }

        public static int Int(JObject args, string name, int defaultValue, int min, int max)
        {
            var value = Number(args, name);
            if (value == null)
            {
                return defaultValue;
            }

            if (value != Math.Floor(value.Value) || value < min || value > max)
            {
                throw new McpToolException($"'{name}' must be a whole number between {min} and {max}.");
            }

            return (int)value.Value;
        }

        /// <summary>Accepts a single string or an array of strings.</summary>
        public static List<string> StringList(JObject args, string name)
        {
            var token = Get(args, name);
            if (token == null)
            {
                return null;
            }

            if (token.Type == JTokenType.String)
            {
                token = new JArray(token);
            }

            if (!(token is JArray array) || array.Any(t => t.Type != JTokenType.String))
            {
                throw new McpToolException($"'{name}' must be an array of strings.");
            }

            var values = array.Select(t => t.Value<string>().Trim()).Where(v => v.Length > 0).ToList();
            return values.Count == 0 ? null : values;
        }

        public static DateTime? Date(JObject args, string name)
        {
            var value = String(args, name);
            if (value == null)
            {
                return null;
            }

            if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw new McpToolException($"'{name}' must be a date in YYYY-MM-DD format.");
            }

            return date;
        }

        public static string Enum(JObject args, string name, IEnumerable<string> allowed, string defaultValue)
        {
            var value = String(args, name);
            if (value == null)
            {
                return defaultValue;
            }

            var match = allowed.FirstOrDefault(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                throw new McpToolException($"'{name}' must be one of: {string.Join(", ", allowed)}.");
            }

            return match;
        }

        private static JToken Get(JObject args, string name)
        {
            var token = args[name];
            return token == null || token.Type == JTokenType.Null ? null : token;
        }
    }
}
