using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace BitplaneRobotI
{
    /// <summary>Bandcamp のチャレンジページに阻まれたことを表す例外。</summary>
    internal sealed class BcChallengeException : Exception
    {
        public BcChallengeException() : base("bandcamp challenge page") { }
    }

    /// <summary>
    /// Bandcamp セッション系ブリッジの実処理。Electron 版 main.js の
    /// Bandcamp 節（bcFetchHtml / bcResolveFan / bcLoadCollection / 各 IPC
    /// ハンドラとパーサ群）の移植。パーサは PWA 側の純粋関数・Electron 側の
    /// 複製と同じ規則で、実ページに対する検証が正。
    ///
    /// セッション共有の仕組みは Electron と異なる:
    /// - Electron: defaultSession の Cookie を session.fetch が使う
    /// - C# 版: 全 WebView2 が同一プロファイルを共有し、HTTP 取得は
    ///   CookieManager から Cookie を読み出して HttpClient に渡す。
    ///   応答で得た Cookie（クリアランス等）は CookieManager へ書き戻す
    /// </summary>
    internal sealed class BandcampService : IDisposable
    {
        private readonly App _app;
        private FanInfo? _fanCache;
        private (string FanId, HashSet<string> Keys)? _collectionCache;
        private FetchWindow? _fetchWindow;
        private LoginWindow? _loginWindow;

        public BandcampService(App app) { _app = app; }

        private sealed class FanInfo
        {
            public bool LoggedIn;
            public string? FanId;
            public string? Username;
        }

        private CoreWebView2CookieManager? CookieManager
        {
            get
            {
                try { return _app.MainWin?.View?.CoreWebView2?.CookieManager; }
                catch { return null; }
            }
        }

        // ---------------- ブリッジ入口 ----------------

        public async Task<object?> DispatchAsync(string method, JsonElement args)
        {
            switch (method)
            {
                case "openLogin":
                    OpenLogin();
                    return null;
                case "loginState":
                    return await LoginStateAsync();
                case "owns":
                    return await OwnsAsync(BridgeArgs.ArgString(args, 0), BridgeArgs.ArgId(args, 1));
                case "resolveUrl":
                    return await ResolveUrlAsync(BridgeArgs.ArgString(args, 0));
                case "search":
                    return await SearchAsync(BridgeArgs.ArgString(args, 0));
                case "fetchMusicPage":
                    return await FetchMusicPageAsync(BridgeArgs.ArgString(args, 0));
                default:
                    return null;
            }
        }

        private static Dictionary<string, object?> Error(string reason) =>
            new() { ["status"] = "error", ["reason"] = reason };

        private static Dictionary<string, object?> Status(string status) =>
            new() { ["status"] = status };

        private static void LogFailure(string what, Exception ex) =>
            Console.WriteLine("[Bitplane Robot I] bandcamp " + what + " failed: " + ex.Message);

        // 取得系ブリッジ共通の失敗応答（チャレンジだけ理由を分ける）
        private static Dictionary<string, object?> FetchFailure(string what, Exception ex)
        {
            LogFailure(what, ex);
            return Error(ex is BcChallengeException ? "challenge" : "fetch");
        }

        // ---------------- 各ブリッジ処理 ----------------

        private async Task<object> LoginStateAsync()
        {
            try
            {
                var fan = await ResolveFanAsync();
                var d = new Dictionary<string, object?> { ["loggedIn"] = fan.LoggedIn };
                if (!string.IsNullOrEmpty(fan.Username)) d["username"] = fan.Username;
                return d;
            }
            catch (Exception ex)
            {
                LogFailure("login-state", ex);
                return new Dictionary<string, object?> { ["loggedIn"] = false, ["error"] = true };
            }
        }

        private async Task<object> OwnsAsync(string? kind, string id)
        {
            if ((kind != "album" && kind != "track") || !IsDigits(id))
                return Status("unknown");
            try
            {
                var fan = await ResolveFanAsync();
                if (!fan.LoggedIn) return Status("not-logged-in");
                if (string.IsNullOrEmpty(fan.FanId)) return Status("unknown");
                var keys = await LoadCollectionAsync(fan.FanId!);
                var owned = keys.Contains(kind + ":" + id) || keys.Contains("any:" + id);
                return Status(owned ? "owned" : "not-owned");
            }
            catch (Exception ex)
            {
                LogFailure("owns", ex);
                return Status("unknown");
            }
        }

        private async Task<object> ResolveUrlAsync(string? rawUrl)
        {
            var url = (rawUrl ?? "").Trim();
            if (!BandcampParsers.IsResolvableUrl(url)) return Error("url");
            try
            {
                var html = await FetchHtmlAsync(url);
                var album = BandcampParsers.ParseTralbumPage(html, url);
                if (album == null) return Error("parse");
                return new Dictionary<string, object?> { ["status"] = "ok", ["album"] = album };
            }
            catch (Exception ex)
            {
                return FetchFailure("resolve-url", ex);
            }
        }

        private async Task<object> SearchAsync(string? rawQuery)
        {
            var q = (rawQuery ?? "").Trim();
            if (q.Length == 0 || q.Length > 200) return Error("query");
            try
            {
                var html = await FetchHtmlAsync("https://bandcamp.com/search?q=" + Uri.EscapeDataString(q));
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["results"] = BandcampParsers.ParseSearchResults(html),
                };
            }
            catch (Exception ex)
            {
                return FetchFailure("search", ex);
            }
        }

        private async Task<object> FetchMusicPageAsync(string? rawUrl)
        {
            var musicUrl = BandcampParsers.MusicPageUrl(rawUrl);
            if (musicUrl.Length == 0) return Error("url");
            try
            {
                var html = await FetchHtmlAsync(musicUrl);
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["items"] = BandcampParsers.ParseMusicPage(html, musicUrl),
                };
            }
            catch (Exception ex)
            {
                return FetchFailure("fetch-music-page", ex);
            }
        }

        // ---------------- ログインウィンドウ ----------------

        private void OpenLogin()
        {
            if (_loginWindow != null)
            {
                _loginWindow.Activate();
                return;
            }
            var win = new LoginWindow(_app);
            _loginWindow = win;
            win.Closed += (_, _) =>
            {
                if (_loginWindow == win) _loginWindow = null;
                InvalidateFanCache();
            };
            win.Show();
        }

        private void InvalidateFanCache()
        {
            _fanCache = null;
            _collectionCache = null;
        }

        // ---------------- fan / コレクション ----------------

        private async Task<FanInfo> ResolveFanAsync()
        {
            if (_fanCache != null) return _fanCache;
            var (http, container) = await CreateHttpAsync();
            using (http)
            {
                var hasIdentity = false;
                foreach (Cookie c in container.GetCookies(new Uri(AppConfig.BandcampHome)))
                    if (c.Name == "identity") { hasIdentity = true; break; }

                using var req = NewGet(AppConfig.BandcampHome);
                using var res = await http.SendAsync(req);
                if (!res.IsSuccessStatusCode)
                    throw new Exception("bandcamp.com HTTP " + (int)res.StatusCode);
                var html = await res.Content.ReadAsStringAsync();
                var (fanId, username) = BandcampParsers.ParseFan(html);
                _fanCache = new FanInfo
                {
                    LoggedIn = fanId != null || hasIdentity,
                    FanId = fanId,
                    Username = username,
                };
                return _fanCache;
            }
        }

        private async Task<HashSet<string>> LoadCollectionAsync(string fanId)
        {
            if (_collectionCache is { } cache && cache.FanId == fanId) return cache.Keys;
            var keys = new HashSet<string>();
            var (http, _) = await CreateHttpAsync();
            using (http)
            {
                var token = "9999999999:0";
                for (var page = 0; page < 40; page++)
                {
                    var body = JsonSerializer.Serialize(new
                    {
                        fan_id = long.TryParse(fanId, out var n) ? n : 0,
                        older_than_token = token,
                        count = 100,
                    });
                    using var req = new HttpRequestMessage(HttpMethod.Post,
                        "https://bandcamp.com/api/fancollection/1/collection_items");
                    req.Headers.TryAddWithoutValidation("User-Agent", AppConfig.BandcampUserAgent);
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    using var res = await http.SendAsync(req);
                    if (!res.IsSuccessStatusCode)
                        throw new Exception("collection_items HTTP " + (int)res.StatusCode);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.True)
                        throw new Exception("collection_items: unexpected response");
                    if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                        throw new Exception("collection_items: unexpected response");
                    foreach (var it in items.EnumerateArray())
                    {
                        if (!it.TryGetProperty("item_id", out var idEl)) continue;
                        var idStr = idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString();
                        if (string.IsNullOrEmpty(idStr)) continue;
                        var type = it.TryGetProperty("item_type", out var t) ? t.GetString() : null;
                        if (type == "a") keys.Add("album:" + idStr);
                        else if (type == "t") keys.Add("track:" + idStr);
                        keys.Add("any:" + idStr);
                    }
                    var more = root.TryGetProperty("more_available", out var m) && m.ValueKind == JsonValueKind.True;
                    var last = root.TryGetProperty("last_token", out var lt) ? lt.GetString() : null;
                    if (!more || string.IsNullOrEmpty(last) || last == token) break;
                    token = last!;
                }
            }
            _collectionCache = (fanId, keys);
            return keys;
        }

        // ---------------- HTML 取得（高速路＋チャレンジ時は隠しウィンドウ） ----------------

        private async Task<string> FetchHtmlAsync(string url)
        {
            var (http, container) = await CreateHttpAsync();
            using (http)
            {
                using var req = NewGet(url);
                using var res = await http.SendAsync(req);
                if (!res.IsSuccessStatusCode)
                    throw new Exception("bandcamp HTTP " + (int)res.StatusCode);
                var html = await res.Content.ReadAsStringAsync();
                WriteBackCookies(container, new Uri(url));
                if (!BandcampParsers.IsChallenge(html)) return html;
            }
            var win = await EnsureFetchWindowAsync();
            return await win.FetchAsync(url);
        }

        private async Task<FetchWindow> EnsureFetchWindowAsync()
        {
            if (_fetchWindow != null) return _fetchWindow;
            var win = new FetchWindow(_app);
            _fetchWindow = win;
            win.Closed += (_, _) => { if (_fetchWindow == win) _fetchWindow = null; };
            await win.InitAsync();
            return win;
        }

        private static HttpRequestMessage NewGet(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", AppConfig.BandcampUserAgent);
            return req;
        }

        private static bool IsDigits(string s)
        {
            if (s.Length == 0) return false;
            foreach (var c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        // ---------------- Cookie の読み書き（WebView2 プロファイルと共有） ----------------

        private async Task<(HttpClient, CookieContainer)> CreateHttpAsync()
        {
            var container = new CookieContainer();
            var mgr = CookieManager;
            if (mgr != null)
            {
                try
                {
                    var cookies = await mgr.GetCookiesAsync("https://bandcamp.com/");
                    foreach (var c in cookies)
                    {
                        try
                        {
                            container.Add(new Cookie(c.Name, c.Value,
                                string.IsNullOrEmpty(c.Path) ? "/" : c.Path, c.Domain));
                        }
                        catch { /* 壊れた Cookie は読み飛ばす */ }
                    }
                }
                catch { /* Cookie が引けなくても取得自体は試す */ }
            }
            var handler = new HttpClientHandler
            {
                CookieContainer = container,
                UseCookies = true,
                AutomaticDecompression = DecompressionMethods.All,
            };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            return (http, container);
        }

        private void WriteBackCookies(CookieContainer container, Uri uri)
        {
            var mgr = CookieManager;
            if (mgr == null) return;
            try
            {
                foreach (Cookie c in container.GetCookies(uri))
                {
                    try
                    {
                        var wc = mgr.CreateCookie(c.Name, c.Value,
                            string.IsNullOrEmpty(c.Domain) ? ".bandcamp.com" : c.Domain,
                            string.IsNullOrEmpty(c.Path) ? "/" : c.Path);
                        wc.IsSecure = c.Secure;
                        wc.IsHttpOnly = c.HttpOnly;
                        if (c.Expires != DateTime.MinValue) wc.Expires = c.Expires;
                        mgr.AddOrUpdateCookie(wc);
                    }
                    catch { /* 個別の書き戻し失敗は無視 */ }
                }
            }
            catch { /* 全体が失敗しても取得結果は返す */ }
        }

        public void Dispose()
        {
            try { _loginWindow?.Close(); } catch { }
            try { _fetchWindow?.Close(); } catch { }
        }
    }
}
