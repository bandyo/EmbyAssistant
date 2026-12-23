using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public static class CommonUtility
    {
        private static readonly Regex MovieDbApiKeyRegex = new Regex("^[a-fA-F0-9]{32}$", RegexOptions.Compiled);
        private static readonly Regex NaturalTokenRegex = new Regex(@"(\d+)", RegexOptions.Compiled);

        public static readonly string[] DefaultProxyWhitelistDomains =
        {
            "*.mb3admin.com",
            "*.embydata.com",
            "*.emby.media",
            "*.emby.tv",
            "*.github.com",
            "*.githubusercontent.com",
            "*.themoviedb.org",
            "*.tmdb.org",
            "*.thetvdb.com",
            "*.omdbapi.com",
            "*.fanart.tv",
            "*.anidb.net",
            "*.anilist.co",
            "*.anisearch.de",
            "*.trakt.tv",
            "*.opensubtitles.com",
            "*.musicbrainz.org",
            "*.theaudiodb.com",
            "*.discogs.com",
            "*.telegram.org",
            "*.discord.com",
            "*.wikidata.org",
            "*.mdblist.com",
            "*.introdb.app",
            "*.theintrodb.org",
            "*.skipdb.tv"
        };

        public static bool IsValidHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url, UriKind.Absolute, out var uriResult) &&
                   (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps);
        }

        public static bool IsValidMovieDbApiKey(string apiKey) =>
            !string.IsNullOrWhiteSpace(apiKey) && MovieDbApiKeyRegex.IsMatch(apiKey);

        public static bool IsValidProxyUrl(string proxyUrl)
        {
            try
            {
                var uri = new Uri(proxyUrl);
                return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                       (uri.IsDefaultPort || (uri.Port > 0 && uri.Port <= 65535)) &&
                       (string.IsNullOrEmpty(uri.UserInfo) || uri.UserInfo.Contains(":"));
            }
            catch
            {
                return false;
            }
        }

        public static bool TryParseProxyUrl(string proxyUrl, out string scheme, out string host, out int port,
            out string username, out string password)
        {
            scheme = string.Empty;
            host = string.Empty;
            port = 0;
            username = string.Empty;
            password = string.Empty;

            try
            {
                var uri = new Uri(proxyUrl);
                if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                {
                    scheme = uri.Scheme;
                    host = uri.Host;
                    port = uri.IsDefaultPort ? (uri.Scheme == Uri.UriSchemeHttp ? 80 : 443) : uri.Port;

                    if (!string.IsNullOrEmpty(uri.UserInfo))
                    {
                        var idx = uri.UserInfo.IndexOf(':');
                        if (idx >= 0)
                        {
                            username = Uri.UnescapeDataString(uri.UserInfo.Substring(0, idx));
                            password = Uri.UnescapeDataString(uri.UserInfo.Substring(idx + 1));
                        }
                        else
                        {
                            username = Uri.UnescapeDataString(uri.UserInfo);
                        }
                    }

                    return true;
                }
            }
            catch
            {
                // ignored
            }

            return false;
        }

        public static bool IsPrivateOrLoopbackHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

            if (IPAddress.TryParse(host, out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var bytes = ip.GetAddressBytes();
                    // 10.0.0.0/8
                    if (bytes[0] == 10) return true;
                    // 172.16.0.0/12
                    if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
                    // 192.168.0.0/16
                    if (bytes[0] == 192 && bytes[1] == 168) return true;
                    // 127.0.0.0/8
                    if (bytes[0] == 127) return true;
                }
            }

            return false;
        }

        public static bool MatchesDomainPattern(string host, string pattern)
        {
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(pattern)) return false;

            host = host.Trim().ToLowerInvariant();
            pattern = pattern.Trim().ToLowerInvariant();

            if (pattern.StartsWith("*."))
            {
                var suffix = pattern.Substring(1); // ".domain.com"
                var bare = pattern.Substring(2);   // "domain.com"
                return host == bare || host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldUseProxy(Uri targetUri, Options.ProxyServerMode mode, string customWhitelist = null)
        {
            if (targetUri == null) return false;
            var host = targetUri.Host;
            if (IsPrivateOrLoopbackHost(host)) return false;

            if (mode == Options.ProxyServerMode.GlobalProxy)
                return true;

            foreach (var pattern in DefaultProxyWhitelistDomains)
            {
                if (MatchesDomainPattern(host, pattern)) return true;
            }

            if (!string.IsNullOrWhiteSpace(customWhitelist))
            {
                var extras = customWhitelist.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var pattern in extras)
                {
                    if (MatchesDomainPattern(host, pattern)) return true;
                }
            }

            return false;
        }

        public static async Task<(bool IsReachable, double? HttpPingMs)> CheckProxyReachabilityAsync(
            string scheme, string host, int port, string username, string password, int timeoutMs = 2000)
        {
            var probeUrls = new[]
            {
                "http://www.gstatic.com/generate_204",
                "http://www.google.com/generate_204",
                "http://cp.cloudflare.com/generate_204"
            };

            try
            {
                var proxyUri = new UriBuilder(scheme, host, port).Uri;
                using var handler = new HttpClientHandler
                {
                    UseProxy = true,
                    Proxy = new WebProxy(proxyUri)
                    {
                        Credentials = !string.IsNullOrEmpty(username)
                            ? new NetworkCredential(username, password)
                            : null
                    }
                };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };

                var sw = Stopwatch.StartNew();
                var tasks = probeUrls.Select(u => client.GetAsync(u)).ToList();

                while (tasks.Count > 0)
                {
                    var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                    tasks.Remove(finished);
                    try
                    {
                        var resp = await finished.ConfigureAwait(false);
                        if (resp.StatusCode == HttpStatusCode.NoContent)
                        {
                            sw.Stop();
                            return (true, sw.Elapsed.TotalMilliseconds);
                        }
                    }
                    catch
                    {
                        // try next endpoint
                    }
                }
            }
            catch
            {
                // ignored
            }

            return (false, null);
        }

        public static string GenerateFixedCode(string input, string prefix, int length)
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
            return prefix + BitConverter.ToString(hash).Replace("-", "").Substring(0, length).ToLowerInvariant();
        }

        public static long Find(long x, Dictionary<long, long> parent)
        {
            if (parent[x] == x) return x;
            return parent[x] = Find(parent[x], parent);
        }

        public static void Union(long x, long y, Dictionary<long, long> parent)
        {
            var r1 = Find(x, parent);
            var r2 = Find(y, parent);
            if (r1 != r2) parent[r1] = r2;
        }

        public static bool IsDirectoryEmpty(string directoryPath)
        {
            if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath)) return false;
            return !Directory.EnumerateFileSystemEntries(directoryPath).Take(1).Any();
        }

        public static double LevenshteinSimilarity(string str1, string str2)
        {
            str1 ??= string.Empty;
            str2 ??= string.Empty;
            if (str1.Length == 0 && str2.Length == 0) return 1.0;

            int n = str1.Length;
            int m = str2.Length;
            var d = new int[n + 1, m + 1];

            for (int i = 0; i <= n; i++) d[i, 0] = i;
            for (int j = 0; j <= m; j++) d[0, j] = j;

            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    int cost = str1[i - 1] == str2[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                }
            }

            int dist = d[n, m];
            return 1.0 - (dist / (double)Math.Max(n, m));
        }

        /// <summary>
        /// Natural string comparison so "白蛇：缘起" sorts before "白蛇2：青蛇劫起" and "第2集" before "第10集".
        /// </summary>
        public static int NaturalCompare(string x, string y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            // Normalize common full-width punctuation separators for natural franchise ordering
            var nx = NormalizeForNaturalSort(x);
            var ny = NormalizeForNaturalSort(y);

            var tx = NaturalTokenRegex.Split(nx);
            var ty = NaturalTokenRegex.Split(ny);

            int len = Math.Min(tx.Length, ty.Length);
            for (int i = 0; i < len; i++)
            {
                var sx = tx[i];
                var sy = ty[i];
                if (string.Equals(sx, sy, StringComparison.OrdinalIgnoreCase)) continue;

                bool xIsNum = long.TryParse(sx, out var numX);
                bool yIsNum = long.TryParse(sy, out var numY);

                if (xIsNum && yIsNum)
                {
                    var cmp = numX.CompareTo(numY);
                    if (cmp != 0) return cmp;
                }
                else
                {
                    // If one token is a prefix of the other followed by a separator (e.g. "白蛇:缘起" vs "白蛇" + "2"),
                    // ensure the unnumbered first installment ("白蛇：缘起") precedes sequel ("白蛇2：青蛇劫起").
                    if (sy.Length > 0 && sx.Length > sy.Length &&
                        sx.StartsWith(sy, StringComparison.OrdinalIgnoreCase) &&
                        IsTitleSeparator(sx[sy.Length]) &&
                        i + 1 < ty.Length && long.TryParse(ty[i + 1], out _))
                    {
                        return -1;
                    }
                    if (sx.Length > 0 && sy.Length > sx.Length &&
                        sy.StartsWith(sx, StringComparison.OrdinalIgnoreCase) &&
                        IsTitleSeparator(sy[sx.Length]) &&
                        i + 1 < tx.Length && long.TryParse(tx[i + 1], out _))
                    {
                        return 1;
                    }

                    var cmp = string.Compare(sx, sy, StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp;
                }
            }

            return tx.Length.CompareTo(ty.Length);
        }

        private static bool IsTitleSeparator(char ch) =>
            ch == ':' || ch == '：' || ch == ' ' || ch == '-' || ch == '·';

        private static string NormalizeForNaturalSort(string input)
        {
            return input.Replace('：', ':').Replace('　', ' ').Trim();
        }

        /// <summary>
        /// Parses Chinese numerals (e.g. "一", "二", "十", "十二", "二十三") or Arabic digits into an integer.
        /// Used for Douban season title matching ("第X季").
        /// </summary>
        public static int? ParseChineseOrArabicNumber(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();

            if (int.TryParse(text, out var arabic)) return arabic;

            var digits = new Dictionary<char, int>
            {
                ['零'] = 0, ['〇'] = 0,
                ['一'] = 1, ['二'] = 2, ['两'] = 2, ['兩'] = 2,
                ['三'] = 3, ['四'] = 4, ['五'] = 5,
                ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
            };

            int total = 0;
            int current = 0;
            bool anyMatched = false;

            foreach (var ch in text)
            {
                if (digits.TryGetValue(ch, out var val))
                {
                    current = val;
                    anyMatched = true;
                }
                else if (ch == '十')
                {
                    total += (current == 0 ? 1 : current) * 10;
                    current = 0;
                    anyMatched = true;
                }
                else if (ch == '百')
                {
                    total += (current == 0 ? 1 : current) * 100;
                    current = 0;
                    anyMatched = true;
                }
                else
                {
                    return null;
                }
            }

            if (!anyMatched) return null;
            return total + current;
        }
    }
}
