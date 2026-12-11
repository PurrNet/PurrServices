using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PurrNet.Functions
{
    /// <summary>
    /// The backend's signature on what it sends: <c>PurrNet-Signature: t=&lt;unix seconds&gt;,k=&lt;key id&gt;,v1=&lt;hex
    /// HMAC-SHA256 of "&lt;t&gt;.&lt;body&gt;"&gt;</c>, the same as PurrNet Backend's <c>src/functions/signing.ts</c>.
    /// </summary>
    public static class FunctionSignature
    {
        public const string Header = "PurrNet-Signature";
        public const int ToleranceSeconds = 300;
        static readonly Regex Digits = new Regex("^[0-9]{1,12}$", RegexOptions.CultureInvariant);
        static readonly Regex Hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Whether <paramref name="header"/> signs <paramref name="body"/> (the exact bytes received) with one of
        /// <paramref name="secrets"/> (key id to secret), within <see cref="ToleranceSeconds"/> of <paramref name="nowSeconds"/>.
        /// Compared in constant time. Answers the key id that signed it, or null.
        /// </summary>
        public static string Verify(string header, byte[] body, IReadOnlyDictionary<string, string> secrets, long nowSeconds)
        {
            if (string.IsNullOrEmpty(header) || body == null || secrets == null) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in header.Split(','))
            {
                var at = part.IndexOf('=');
                if (at <= 0) return null;
                var name = part.Substring(0, at).Trim();
                if (fields.ContainsKey(name)) return null;
                fields[name] = part.Substring(at + 1).Trim();
            }
            if (!fields.TryGetValue("t", out var t) || !fields.TryGetValue("k", out var k) || !fields.TryGetValue("v1", out var v1)) return null;
            if (!Digits.IsMatch(t) || !Hex64.IsMatch(v1)) return null;
            var timestamp = long.Parse(t, System.Globalization.CultureInfo.InvariantCulture);
            if (Math.Abs(nowSeconds - timestamp) > ToleranceSeconds) return null;
            if (!secrets.TryGetValue(k, out var secret) || string.IsNullOrEmpty(secret)) return null;
            var expected = Mac(secret, t, body);
            var given = FromHex(v1);
            return CryptographicOperations.FixedTimeEquals(expected, given) ? k : null;
        }

        /// <summary>The header value the backend would send: for tests and tools that call an endpoint as the backend does.</summary>
        public static string Sign(string keyId, string secret, long timestamp, byte[] body)
        {
            var t = timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return $"t={t},k={keyId},v1={ToHex(Mac(secret, t, body))}";
        }

        // Convert.ToHexString and FromHexString are .NET 5+: this file is also compiled by Unity (C# 9, .NET Standard 2.1).
        static string ToHex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) text.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return text.ToString();
        }

        /// <summary>Lower- or upper-case hex of an even length (the caller checked the pattern).</summary>
        static byte[] FromHex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }

        static byte[] Mac(string secret, string t, byte[] body)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var prefix = Encoding.UTF8.GetBytes(t + ".");
            var data = new byte[prefix.Length + body.Length];
            Buffer.BlockCopy(prefix, 0, data, 0, prefix.Length);
            Buffer.BlockCopy(body, 0, data, prefix.Length, body.Length);
            return hmac.ComputeHash(data);
        }
    }
}
