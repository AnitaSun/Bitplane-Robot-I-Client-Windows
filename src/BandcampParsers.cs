using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BitplaneRobotI
{
    /// <summary>
    /// Bandcamp ページのパーサ群。正は PWA 側（common/bandcamp-parse.js /
    /// common/resolver.js）の純粋関数で、直したら両方直す。
    /// 返り値はブリッジ契約の JSON 形にそのままシリアライズできる辞書で返す。
    /// </summary>
    internal static class BandcampParsers
    {
        // ---------- 小物 ----------

        public static string DecodeEntities(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s!
                .Replace("&quot;", "\"")
                .Replace("&#039;", "'").Replace("&#39;", "'").Replace("&apos;", "'")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&amp;", "&");
        }

        public static string StripTags(string? html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            var s = Regex.Replace(html!, @"</(div|li|p|tr)>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<[^>]*>", "");
            return DecodeEntities(s);
        }

        public static string ArtworkUrl(string? artIdRaw)
        {
            var id = Regex.Replace(artIdRaw ?? "", @"\D", "");
            if (id.Length == 0) return "";
            return "https://f4.bcbits.com/img/a" + id.PadLeft(10, '0') + "_10.jpg";
        }

        private static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();

        // ---------- チャレンジ検出 ----------

        private static readonly Regex ChallengeRe =
            new("Client Challenge|/_fs-ch-|Enter the characters", RegexOptions.IgnoreCase);
        private static readonly Regex CaptchaRe =
            new("Enter the characters", RegexOptions.IgnoreCase);

        public static bool IsChallenge(string? html) => html != null && ChallengeRe.IsMatch(html);
        public static bool IsCaptcha(string? html) => html != null && CaptchaRe.IsMatch(html);

        // ---------- URL 検証 ----------

        /// <summary>/music 列挙を受け付ける URL の検証（Electron 版 bcMusicPageUrl）。</summary>
        public static string MusicPageUrl(string? u)
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var url)) return "";
            if (url.Scheme != "https") return "";
            var host = url.Host.ToLowerInvariant();
            if (host != "bandcamp.com" && !host.EndsWith(".bandcamp.com")) return "";
            var path = url.AbsolutePath;
            if (path != "/" && path != "/music" && path != "/music/") return "";
            return url.GetLeftPart(UriPartial.Authority) + "/music";
        }

        /// <summary>解決対象 URL の検証（Electron 版 isBcResolvableUrl）。</summary>
        public static bool IsResolvableUrl(string? u)
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var url)) return false;
            if (url.Scheme != "http" && url.Scheme != "https") return false;
            if (!Regex.IsMatch(url.AbsolutePath, @"/(album|track)/[^/?#]+")) return false;
            var host = url.Host.ToLowerInvariant();
            if (host == "youtu.be" || host.EndsWith(".youtube.com") || host.EndsWith(".spotify.com")) return false;
            return true;
        }

        // ---------- fan（ログイン状態） ----------

        public static (string? FanId, string? Username) ParseFan(string html)
        {
            if (string.IsNullOrEmpty(html)) return (null, null);
            var fanM = Regex.Match(html, "\"fan_id\"\\s*:\\s*(\\d+)");
            if (!fanM.Success) fanM = Regex.Match(html, "fan_id&quot;\\s*:\\s*(\\d+)");
            var userM = Regex.Match(html, "\"fan_id\"\\s*:\\s*\\d+[^}]{0,200}?\"username\"\\s*:\\s*\"([^\"]+)\"");
            if (!userM.Success)
                userM = Regex.Match(html, "fan_id&quot;\\s*:\\s*\\d+[^}]{0,200}?username&quot;\\s*:\\s*&quot;([^&]+)&quot;");
            return (fanM.Success ? fanM.Groups[1].Value : null,
                    userM.Success ? userM.Groups[1].Value : null);
        }

        // JS 版の型強制に合わせる: 文字列はそのまま、数値・真偽値は
        // 文字列化する。nullMeansEmpty=false は JS の String(x || "") 相当
        // （0 / false / null / 欠落は空文字）、true は
        // (x != null ? String(x) : "") 相当（0 / false も文字列化する）。
        private static string JsScalarToString(JsonElement el, bool nullMeansEmpty)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString() ?? "";
                case JsonValueKind.Number:
                    if (!nullMeansEmpty && el.TryGetDouble(out var num) && num == 0) return "";
                    return el.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return nullMeansEmpty ? "false" : "";
                default:
                    return "";
            }
        }

        private static string JsStringOrEmpty(JsonElement obj, string prop, bool nullMeansEmpty) =>
            obj.TryGetProperty(prop, out var el) ? JsScalarToString(el, nullMeansEmpty) : "";

        // ---------- アルバム／曲ページ ----------

        public static Dictionary<string, object?>? ParseTralbumPage(string html, string pageUrl)
        {
            if (string.IsNullOrEmpty(html)) return null;
            string albumId = "", title = "", artist = "", artId = "", kind = "album";

            var m = Regex.Match(html, "data-tralbum=\"([^\"]*)\"");
            if (m.Success)
            {
                try
                {
                    using var doc = JsonDocument.Parse(DecodeEntities(m.Groups[1].Value));
                    var data = doc.RootElement;
                    // 優先順位は JS 版 parseTralbumPage と同じ:
                    // art_id はトップレベル（null でなければ）→ current、
                    // artist はトップレベル（空でなければ）→ current。
                    // current が無ければトップレベルも読まない（JS と同じ）。
                    if (data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("current", out var cur) &&
                        cur.ValueKind == JsonValueKind.Object)
                    {
                        albumId = JsStringOrEmpty(cur, "id", nullMeansEmpty: true);
                        title = JsStringOrEmpty(cur, "title", nullMeansEmpty: false);
                        kind = JsStringOrEmpty(cur, "type", nullMeansEmpty: false) == "track" ? "track" : "album";
                        var rawArt = data.TryGetProperty("art_id", out var topArt) &&
                                     topArt.ValueKind != JsonValueKind.Null
                            ? topArt
                            : (cur.TryGetProperty("art_id", out var curArt) ? curArt : default);
                        artId = JsScalarToString(rawArt, nullMeansEmpty: true);
                        artist = JsStringOrEmpty(data, "artist", nullMeansEmpty: false);
                        if (artist.Length == 0)
                            artist = JsStringOrEmpty(cur, "artist", nullMeansEmpty: false);
                    }
                }
                catch { /* JSON が壊れていたら og: にフォールバック */ }
            }

            string Og(string prop)
            {
                var mm = Regex.Match(html, "<meta[^>]+property=[\"']og:" + prop + "[\"'][^>]+content=[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase);
                if (!mm.Success)
                    mm = Regex.Match(html, "<meta[^>]+content=[\"']([^\"']*)[\"'][^>]+property=[\"']og:" + prop + "[\"']", RegexOptions.IgnoreCase);
                return mm.Success ? DecodeEntities(mm.Groups[1].Value) : "";
            }

            if (artId.Length == 0)
            {
                var im = Regex.Match(Og("image"), @"/a(\d+)_\d+\.jpg");
                if (im.Success) artId = im.Groups[1].Value;
            }
            if (title.Length == 0)
                title = Regex.Replace(Og("title"), @",\s*by\s+.+$", "", RegexOptions.IgnoreCase).Trim();
            if (artist.Length == 0)
            {
                var bm = Regex.Match(Og("title"), @",\s*by\s+(.+)$", RegexOptions.IgnoreCase);
                artist = bm.Success ? bm.Groups[1].Value.Trim() : Og("site_name");
            }
            if (albumId.Length == 0 || title.Length == 0) return null;
            return new Dictionary<string, object?>
            {
                ["kind"] = kind,
                ["albumId"] = albumId,
                ["title"] = title,
                ["artist"] = artist,
                ["artworkUrl"] = ArtworkUrl(artId),
                ["pageUrl"] = pageUrl ?? "",
            };
        }

        // ---------- 検索結果 ----------
        // 正は PWA 側 js/models/bandcamp.js の parseBandcampSearchResults。
        // 結果ブロック（li.searchresult）単位で .heading / .title / .subhead の
        // 役割で切り分ける。見出しリンク内に種別表示（ALBUM / アルバム等、
        // 表示ロケールで変わる）が同居してもタイトルと取り違えないため
        // （2026-12-13 実機: 日本語ロケールで全行「アルバム」表示になった）。

        private static bool IsKindLabel(string? text) =>
            Regex.IsMatch((text ?? "").Trim(), "^(ALBUM|TRACK|ARTIST|アルバム|トラック|曲|アーティスト)$",
                RegexOptions.IgnoreCase);

        // タイトルが取れないときの最後の砦: URL スラッグを開く（種別ラベルだけにしない）
        private static string TitleFromUrl(string url)
        {
            var m = Regex.Match(url ?? "", @"/(?:album|track)/([^/?#]+)");
            if (!m.Success) return "";
            var slug = m.Groups[1].Value;
            try { slug = Uri.UnescapeDataString(slug); } catch { /* そのまま使う */ }
            return Collapse(Regex.Replace(slug, @"[-_]+", " "));
        }

        // アーティストが取れないときの最後の砦: bandcamp.com のサブドメイン
        private static string ArtistFromUrl(string url)
        {
            var m = Regex.Match(url ?? "", @"^https?://([^.]+)\.bandcamp\.com(?:/|$)", RegexOptions.IgnoreCase);
            return m.Success && m.Groups[1].Value.ToLowerInvariant() != "www" ? m.Groups[1].Value : "";
        }

        private static string CleanArtist(string? text) =>
            Regex.Replace(Collapse(text ?? ""), @"^(by|アーティスト|作成者)\s*[:：]?\s*", "",
                RegexOptions.IgnoreCase).Trim();

        private static string CleanBcUrl(string raw)
        {
            var url = Regex.Replace(DecodeEntities(raw), "/$", "");
            return url.Split('?', '#')[0];
        }

        // .title 要素があればそこから、無ければ（または種別ラベルだけなら）
        // 行単位で種別表示を読み飛ばした先頭行をタイトルとする。
        // blockMode（結果ブロック単位）では genre 等の行と by 表記も除く。
        private static string TitleFromFragment(string fragment, bool blockMode)
        {
            var titleEl = Regex.Match(fragment,
                "<[^>]*class=\"[^\"]*\\btitle\\b[^\"]*\"[^>]*>([\\s\\S]*?)</[a-z]+>", RegexOptions.IgnoreCase);
            var title = titleEl.Success ? Collapse(StripTags(titleEl.Groups[1].Value)) : "";
            if (title.Length > 0 && !IsKindLabel(title)) return title;
            // .heading は入れ子 div を含むため、断片全体の行から拾う
            var text = blockMode
                ? Regex.Replace(fragment,
                    "<[^>]*class=\"[^\"]*\\b(genre|released|itemurl)\\b[^\"]*\"[^>]*>[\\s\\S]*?</div>",
                    "", RegexOptions.IgnoreCase)
                : fragment;
            var lines = new List<string>();
            foreach (var line in StripTags(text).Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                if (blockMode &&
                    Regex.IsMatch(t, @"^(by|アーティスト|作成者)\s*[:：]?\s", RegexOptions.IgnoreCase)) continue;
                lines.Add(t);
            }
            while (lines.Count > 0 && IsKindLabel(lines[0])) lines.RemoveAt(0);
            return lines.Count > 0 ? Collapse(lines[0]) : "";
        }

        private static string SubheadArtist(string fragment)
        {
            var sub = Regex.Match(fragment,
                "<[^>]*class=\"[^\"]*\\bsubhead\\b[^\"]*\"[^>]*>([\\s\\S]*?)</div>", RegexOptions.IgnoreCase);
            return sub.Success ? CleanArtist(StripTags(sub.Groups[1].Value)) : "";
        }

        private static string SearchArtUrl(string fragment)
        {
            var im = Regex.Match(fragment,
                "<img[^>]+src=\"(https?://f4\\.bcbits\\.com/img/[^\"]+)\"", RegexOptions.IgnoreCase);
            return im.Success ? DecodeEntities(im.Groups[1].Value) : "";
        }

        public static List<Dictionary<string, object?>> ParseSearchResults(string html)
        {
            var outList = new List<Dictionary<string, object?>>();
            if (string.IsNullOrEmpty(html)) return outList;
            var seen = new HashSet<string>();

            void Push(string kind, string title, string artist, string url, string artUrl)
            {
                if (url.Length == 0 || !seen.Add(url)) return;
                if (title.Length == 0 || IsKindLabel(title)) title = TitleFromUrl(url);
                if (artist.Length == 0) artist = ArtistFromUrl(url);
                if (title.Length == 0) return;
                outList.Add(new Dictionary<string, object?>
                {
                    ["kind"] = kind, ["title"] = title, ["artist"] = artist,
                    ["url"] = url, ["artUrl"] = artUrl,
                });
            }

            // 第一候補: 結果ブロック単位
            var liRe = new Regex("<li\\b[^>]*class=\"[^\"]*\\bsearchresult\\b[^\"]*\"[^>]*>([\\s\\S]*?)</li>",
                RegexOptions.IgnoreCase);
            foreach (Match lm in liRe.Matches(html))
            {
                if (outList.Count >= 20) break;
                var block = lm.Groups[1].Value;
                var link = Regex.Match(block,
                    "<a\\b[^>]*?href=\"(https?://[^\\\"]+?/(album|track)/[^\\\"]*)\"", RegexOptions.IgnoreCase);
                if (!link.Success) continue; // アーティスト結果は対象外
                var url = CleanBcUrl(link.Groups[1].Value);
                Push(link.Groups[2].Value,
                    TitleFromFragment(block, blockMode: true),
                    SubheadArtist(block), url, SearchArtUrl(block));
            }
            if (outList.Count > 0) return outList;

            // フォールバック: ブロック構造が無い形ではリンク＋近傍から拾う
            var byUrl = new Dictionary<string, Dictionary<string, string>>();
            var order = new List<Dictionary<string, string>>();
            var re = new Regex("<a\\b[^>]*?href=\"(https?://[^\\\"]+?/(album|track)/[^\\\"]*)\"[^>]*>([\\s\\S]*?)</a>",
                RegexOptions.IgnoreCase);
            foreach (Match m in re.Matches(html))
            {
                var url = CleanBcUrl(m.Groups[1].Value);
                if (!byUrl.TryGetValue(url, out var rec))
                {
                    rec = new Dictionary<string, string>
                    {
                        ["kind"] = m.Groups[2].Value, ["title"] = "", ["artist"] = "",
                        ["url"] = url, ["artUrl"] = "",
                    };
                    byUrl[url] = rec;
                    order.Add(rec);
                }
                var text = TitleFromFragment(m.Groups[3].Value, blockMode: false);
                if (text.Length > 0 && !IsKindLabel(text) && rec["title"].Length == 0) rec["title"] = text;
                if (rec["artUrl"].Length == 0)
                {
                    rec["artUrl"] = SearchArtUrl(m.Groups[3].Value);
                    if (rec["artUrl"].Length == 0)
                    {
                        var start = Math.Max(0, m.Index - 800);
                        rec["artUrl"] = SearchArtUrl(html.Substring(start, m.Index - start));
                    }
                }
                if (rec["artist"].Length == 0)
                {
                    var afterStart = m.Index + m.Length;
                    var after = html.Substring(afterStart, Math.Min(1200, html.Length - afterStart));
                    rec["artist"] = SubheadArtist(after);
                    if (rec["artist"].Length == 0)
                    {
                        var linkBy = Regex.Match(after, "by\\s*<a\\b[^>]*>([\\s\\S]*?)</a>", RegexOptions.IgnoreCase);
                        if (linkBy.Success) rec["artist"] = CleanArtist(StripTags(linkBy.Groups[1].Value));
                        else
                        {
                            var textBy = Regex.Match(StripTags(after), "\\bby\\s+([^\\n|]{2,80})");
                            if (textBy.Success) rec["artist"] = CleanArtist(textBy.Groups[1].Value);
                        }
                    }
                }
                if (order.Count >= 40) break;
            }
            foreach (var rec in order)
            {
                Push(rec["kind"], rec["title"], rec["artist"], rec["url"], rec["artUrl"]);
                if (outList.Count >= 20) break;
            }
            return outList;
        }

        // ---------- アーティストページ（/music）の列挙 ----------
        // 正は PWA 側 common/resolver.js の parseBandcampMusicPage。
        // タイトル整形は resolver 側の rsStripTags（タグ→空白、&nbsp;→空白、
        // エンティティ復号順も rsDecodeEntities）に合わせる。検索側の
        // bcStripTags とは規則が違うので混ぜない。

        private static string ResolverDecodeEntities(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s!
                .Replace("&amp;", "&")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&quot;", "\"")
                .Replace("&#039;", "'").Replace("&#39;", "'").Replace("&apos;", "'")
                .Replace("&nbsp;", " ");
        }

        private static string ResolverStripTags(string? html) =>
            Collapse(ResolverDecodeEntities(Regex.Replace(html ?? "", "<[^>]*>", " ")));

        private static string MusicTitle(string fragment)
        {
            var t = Regex.Match(fragment, "<p[^>]*class=\"title\"[^>]*>([\\s\\S]*?)</p>");
            return t.Success ? ResolverStripTags(t.Groups[1].Value) : "";
        }

        private static string MusicArtworkUrl(string fragment)
        {
            var img = Regex.Match(fragment, "<img[^>]+src=\"([^\"]+)\"");
            if (!img.Success) return "";
            var art = Regex.Match(img.Groups[1].Value, @"/a(\d+)_\d+\.jpg");
            return art.Success ? ArtworkUrl(art.Groups[1].Value) : "";
        }

        // JS 版 new URL(href, baseUrl || "https://bandcamp.com/") 相当。
        // href が空・解決不能なら ""（例外は外へ出さない）。
        private static string ResolvePageUrl(string? href, string? baseUrl)
        {
            if (string.IsNullOrEmpty(href)) return "";
            var baseText = string.IsNullOrEmpty(baseUrl) ? "https://bandcamp.com/" : baseUrl;
            if (!Uri.TryCreate(baseText, UriKind.Absolute, out var baseUri)) return "";
            return Uri.TryCreate(baseUri, ResolverDecodeEntities(href), out var abs)
                ? abs.AbsoluteUri : "";
        }

        // JS 版 parseBandcampMusicPage と同じく大文字小文字を区別する
        // （IgnoreCase にすると kind が "ALBUM" 等で返り JS と食い違う）。
        public static List<Dictionary<string, object?>> ParseMusicPage(string html, string baseUrl)
        {
            var items = new List<Dictionary<string, object?>>();
            if (string.IsNullOrEmpty(html)) return items;
            var seen = new HashSet<string>();

            var liRe = new Regex("<li[^>]*data-item-id=\"(album|track)-(\\d+)\"[^>]*>([\\s\\S]*?)</li>" );
            foreach (Match lm in liRe.Matches(html))
            {
                var kind = lm.Groups[1].Value;
                var albumId = lm.Groups[2].Value;
                var block = lm.Groups[3].Value;
                if (!seen.Add(kind + ":" + albumId)) continue;
                var a = Regex.Match(block, "<a[^>]+href=\"([^\"]+)\"");
                items.Add(new Dictionary<string, object?>
                {
                    ["kind"] = kind,
                    ["albumId"] = albumId,
                    ["title"] = MusicTitle(block),
                    ["artworkUrl"] = MusicArtworkUrl(block),
                    ["pageUrl"] = ResolvePageUrl(a.Success ? a.Groups[1].Value : null, baseUrl),
                });
            }

            if (items.Count == 0)
            {
                var seenUrls = new HashSet<string>();
                var linkRe = new Regex("<a[^>]+href=\"((?:https?://[^\\\"]*?)?/(?:album|track)/[^\\\"]+)\"[^>]*>([\\s\\S]*?)</a>" );
                foreach (Match am in linkRe.Matches(html))
                {
                    var inner = am.Groups[2].Value;
                    var title = MusicTitle(inner);
                    if (title.Length == 0) continue;
                    var pageUrl = ResolvePageUrl(am.Groups[1].Value, baseUrl);
                    if (pageUrl.Length == 0 || !seenUrls.Add(pageUrl)) continue;
                    items.Add(new Dictionary<string, object?>
                    {
                        ["kind"] = pageUrl.Contains("/track/") ? "track" : "album",
                        ["albumId"] = "",
                        ["title"] = title,
                        ["artworkUrl"] = MusicArtworkUrl(inner),
                        ["pageUrl"] = pageUrl,
                    });
                }
            }
            return items;
        }
    }
}
