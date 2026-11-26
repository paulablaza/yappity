using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Yappity
{
    // Checks GitHub Releases at most once every 24 hours for standalone .exe builds.
    // Never runs on the Microsoft Store build and never downloads anything on its own.
    internal static class Updater
    {
        const string LatestApiUrl = "https://api.github.com/repos/paulablaza/yappity/releases/latest";
        public const string ReleasesUrl = "https://github.com/paulablaza/yappity/releases/latest";
        const string AllowedUrlPrefix = "https://github.com/paulablaza/yappity/";

        internal sealed class UpdateInfo
        {
            public readonly string Version;
            public readonly string Url;
            public UpdateInfo(string version, string url) { Version = version; Url = url; }
        }

        static readonly HttpClient Http = CreateHttp();

        static HttpClient CreateHttp()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var h = new HttpClient();
            h.Timeout = TimeSpan.FromSeconds(10);
            h.DefaultRequestHeaders.UserAgent.ParseAdd("Yappity/" + App.Version);
            h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return h;
        }

        public static bool IsNewer(string remoteVersion, string currentVersion)
        {
            Version r, c;
            if (!TryParseVersion(remoteVersion, out r) || !TryParseVersion(currentVersion, out c)) return false;
            return r > c;
        }

        static bool TryParseVersion(string raw, out Version ver)
        {
            ver = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            if (s.IndexOf('-') >= 0) return false; // ignore pre-release suffixes
            if (s.IndexOf('.') < 0) s += ".0";
            return Version.TryParse(s, out ver);
        }

        public static UpdateInfo CachedUpdate(Settings s)
        {
            if (StoreApp.IsPackaged || s == null) return null;
            if (!IsNewer(s.LatestKnownVersion, App.Version)) return null;
            string url = !string.IsNullOrEmpty(s.LatestKnownUrl) &&
                s.LatestKnownUrl.StartsWith(AllowedUrlPrefix, StringComparison.OrdinalIgnoreCase)
                ? s.LatestKnownUrl : ReleasesUrl;
            return new UpdateInfo(CleanTag(s.LatestKnownVersion), url);
        }

        static string CleanTag(string tag)
        {
            string s = (tag ?? "").Trim();
            return s.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? s.Substring(1) : s;
        }

        public static bool ShouldCheck(Settings s)
        {
            if (StoreApp.IsPackaged || s == null) return false;
            if (string.IsNullOrWhiteSpace(s.LastUpdateCheckUtc)) return true;
            DateTime lastUtc;
            if (!DateTime.TryParse(s.LastUpdateCheckUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out lastUtc))
                return true;
            return (DateTime.UtcNow - lastUtc).TotalHours >= 24;
        }

        public static async Task<UpdateInfo> CheckIfDueAsync(Settings s)
        {
            if (!ShouldCheck(s)) return CachedUpdate(s);
            s.LastUpdateCheckUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            Store.SaveSettings(s);

            try
            {
                using (var res = await Http.GetAsync(LatestApiUrl).ConfigureAwait(false))
                {
                    if (!res.IsSuccessStatusCode)
                    {
                        Store.Log("Update check returned HTTP " + (int)res.StatusCode);
                        return CachedUpdate(s);
                    }
                    string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var obj = Json.Parse(body) as Dictionary<string, object>;
                    if (obj == null) return CachedUpdate(s);
                    object draftObj, preObj;
                    if (obj.TryGetValue("draft", out draftObj) && draftObj is bool && (bool)draftObj) return CachedUpdate(s);
                    if (obj.TryGetValue("prerelease", out preObj) && preObj is bool && (bool)preObj) return CachedUpdate(s);

                    object tagObj, urlObj;
                    string tag = obj.TryGetValue("tag_name", out tagObj) && tagObj != null ? CleanTag(tagObj.ToString()) : "";
                    string html = obj.TryGetValue("html_url", out urlObj) && urlObj != null ? urlObj.ToString().Trim() : "";
                    if (!html.StartsWith(AllowedUrlPrefix, StringComparison.OrdinalIgnoreCase)) html = ReleasesUrl;

                    if (IsNewer(tag, App.Version))
                    {
                        s.LatestKnownVersion = tag;
                        s.LatestKnownUrl = html;
                        Store.SaveSettings(s);
                        return new UpdateInfo(tag, html);
                    }
                    s.LatestKnownVersion = "";
                    s.LatestKnownUrl = "";
                    Store.SaveSettings(s);
                    return null;
                }
            }
            catch (Exception e)
            {
                Store.Log("Update check failed: " + e.Message);
                return CachedUpdate(s);
            }
        }
    }
}
