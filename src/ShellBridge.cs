using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BitplaneRobotI
{
    /// <summary>
    /// shim（BridgeShim）からの postMessage を受けて、Electron 版 preload の
    /// 各 IPC チャンネルと同じ処理へ振り分けるルーター。ウィンドウごとに
    /// 1つ持ち、送信元がアプリ origin のドキュメントであることを必ず確認する
    /// （Electron 版 isAppSender と同じ防御）。
    ///
    /// プロトコル: ページ → { __shellRpc:1, id?, ns, method, args[] }
    ///             応答   → { __shellRpc:1, id, ok, result | error }
    /// id が無いものは fire-and-forget（windowControls / panelWindow /
    /// appShell / bandcampSession.openLogin / shell.drag）。
    /// </summary>
    internal sealed class ShellBridge
    {
        private readonly App _app;
        private readonly Window _window;
        private readonly WebView2 _view;
        private readonly bool _allowPanelOpen;

        public ShellBridge(App app, Window window, WebView2 view, bool allowPanelOpen)
        {
            _app = app;
            _window = window;
            _view = view;
            _allowPanelOpen = allowPanelOpen;
        }

        public void Attach()
        {
            _view.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        }

        private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            // 送信元ドキュメントの origin を検証する（埋め込み iframe 等からの
            // 呼び出しは受け付けない）。
            var source = e.Source;
            if (string.IsNullOrEmpty(source) || !source.StartsWith(AppConfig.AppOrigin, StringComparison.Ordinal))
                return;

            string raw;
            try { raw = e.TryGetWebMessageAsString(); }
            catch { return; }

            long? id = null;
            string ns, method;
            JsonElement args;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (!root.TryGetProperty("__shellRpc", out var flag) || flag.ValueKind != JsonValueKind.Number)
                    return;
                ns = root.GetProperty("ns").GetString() ?? "";
                method = root.GetProperty("method").GetString() ?? "";
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    id = idEl.GetInt64();
                args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            }
            catch { return; }

            try
            {
                var result = await DispatchAsync(ns, method, args);
                if (id.HasValue) Reply(id.Value, ok: true, result: result, error: null);
            }
            catch (Exception ex)
            {
                if (id.HasValue) Reply(id.Value, ok: false, result: null, error: ex.Message);
            }
        }

        private void Reply(long id, bool ok, object? result, string? error)
        {
            var payload = JsonSerializer.Serialize(new { __shellRpc = 1, id, ok, result, error });
            try { _view.CoreWebView2.PostWebMessageAsJson(payload); } catch { /* 遷移中などは捨てる */ }
        }


        private async Task<object?> DispatchAsync(string ns, string method, JsonElement args)
        {
            switch (ns)
            {
                case "shell":
                    if (method == "drag") NativeDrag.Start(_window);
                    else if (method == "resize") NativeDrag.StartResize(_window, BridgeArgs.ArgString(args, 0));
                    return null;

                case "windowControls":
                    if (method == "minimize") _window.WindowState = WindowState.Minimized;
                    else if (method == "close") _window.Close();
                    else if (method == "setAspect" && _window is MainWindow main)
                        main.SetAspect(BridgeArgs.ArgString(args, 0) == "video");
                    return null;

                case "appShell":
                    if (method == "hardReload") await HardReloadAsync();
                    return null;

                case "panelWindow":
                    if (method == "open" && _allowPanelOpen)
                    {
                        var panelId = BridgeArgs.ArgString(args, 0) ?? "";
                        string? artist = null, album = null, track = null;
                        if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 1 &&
                            args[1].ValueKind == JsonValueKind.Object)
                        {
                            var ctx = args[1];
                            if (ctx.TryGetProperty("artist", out var v) && v.ValueKind == JsonValueKind.String) artist = v.GetString();
                            if (ctx.TryGetProperty("album", out v) && v.ValueKind == JsonValueKind.String) album = v.GetString();
                            if (ctx.TryGetProperty("track", out v) && v.ValueKind == JsonValueKind.String) track = v.GetString();
                        }
                        if (Array.IndexOf(AppConfig.PanelIds, panelId) >= 0)
                            _app.OpenPanel(panelId, PanelContext.Sanitize(artist, album, track));
                    }
                    return null;

                case "bandcampSession":
                    return await _app.Bandcamp.DispatchAsync(method, args);

                default:
                    return null;
            }
        }

        // Electron 版 app:hard-reload と同じ: HTTP キャッシュ（DiskCache）だけを
        // 消して読み直す。IndexedDB には触らない。SW 登録解除と Cache Storage の
        // 削除はページ側（appupdate.js）が済ませてから呼ぶ契約。
        private async Task HardReloadAsync()
        {
            try
            {
                await _view.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache);
            }
            catch { /* 消せなくても読み直しはする */ }
            try { _view.CoreWebView2.Reload(); } catch { }
        }
    }

    /// <summary>OS のウィンドウ移動（タイトルバードラッグ）と辺リサイズを開始する。</summary>
    internal static class NativeDrag
    {
        public static void Start(Window window) => Send(window, NativeMethods.HTCAPTION);

        // shim の辺ストリップ（pointerdown）から OS のリサイズドラッグを開始する。
        // WindowChrome 化（CaptionHeight=0）でリサイズ境界がクライアント領域の
        // 内側へ移り、全面を覆う WebView2 がマウスを食うため、親ウィンドウの
        // WM_NCHITTEST には届かず ResizeBorderThickness が効かなくなっていた
        // （2026-12-13 実機報告: パネル子ウィンドウのサイズ変更不可。メインも同根）。
        // ドラッグ帯と同じ「透明ストリップ→WM_NCLBUTTONDOWN」方式で辺も受ける。
        public static void StartResize(Window window, string? edge)
        {
            var ht = edge switch
            {
                "left" => NativeMethods.HTLEFT,
                "right" => NativeMethods.HTRIGHT,
                "top" => NativeMethods.HTTOP,
                "bottom" => NativeMethods.HTBOTTOM,
                "topleft" => NativeMethods.HTTOPLEFT,
                "topright" => NativeMethods.HTTOPRIGHT,
                "bottomleft" => NativeMethods.HTBOTTOMLEFT,
                "bottomright" => NativeMethods.HTBOTTOMRIGHT,
                _ => 0,
            };
            if (ht != 0) Send(window, ht);
        }

        private static void Send(Window window, int ht)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            NativeMethods.ReleaseCapture();
            NativeMethods.SendMessage(hwnd, NativeMethods.WM_NCLBUTTONDOWN, (IntPtr)ht, IntPtr.Zero);
        }
    }

    /// <summary>ブリッジ引数（JSON 配列）からの取り出し。ShellBridge と
    /// BandcampService で共用する。</summary>
    internal static class BridgeArgs
    {
        public static string? ArgString(JsonElement args, int i)
        {
            if (args.ValueKind != JsonValueKind.Array || args.GetArrayLength() <= i) return null;
            var el = args[i];
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }

        // ID は文字列でも数値でも来る（数値はそのまま文字列化）
        public static string ArgId(JsonElement args, int i)
        {
            if (args.ValueKind != JsonValueKind.Array || args.GetArrayLength() <= i) return "";
            var el = args[i];
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString() ?? "",
                JsonValueKind.Number => el.GetRawText(),
                _ => "",
            };
        }
    }
}
