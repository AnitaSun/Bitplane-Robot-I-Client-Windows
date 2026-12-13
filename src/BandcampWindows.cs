using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BitplaneRobotI
{
    /// <summary>
    /// Bandcamp ページ表示用の素のウィンドウ（shim は注入しない＝ブリッジを
    /// Bandcamp のページへ渡さない。Electron 版のログインウィンドウと同じ扱い）。
    /// セッションは共有プロファイル（同一 Env）で永続化される。
    /// </summary>
    internal class BrowsingWindow : Window
    {
        protected readonly App App;
        public WebView2 View { get; }

        internal BrowsingWindow(App app, string title, int width, int height)
        {
            App = app;
            Title = title;
            Width = width;
            Height = height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Icon = IconHelper.LoadWindowIcon();
            View = new WebView2();
            Content = View;
        }

        public async Task InitAsync()
        {
            await View.EnsureCoreWebView2Async(App.Env);
            var settings = View.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = App.DevToolsEnabled;
            View.DefaultBackgroundColor = System.Drawing.Color.White;
            View.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            // MusicKit authorize 窓は完了時に window.close() で自分を閉じる。
            // WebView2 では WindowCloseRequested を受けないと閉じない。
            View.CoreWebView2.WindowCloseRequested += (_, _) => Close();
        }

        // ポップアップ（ソーシャルログイン等）は同じく素のウィンドウで受ける。
        private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            var deferral = e.GetDeferral();
            try
            {
                var win = new BrowsingWindow(App, "Bandcamp", 480, 720);
                // WebView2 は未表示だと初期化が完了しないため Show() が先
                // （PanelWindow のサブウィンドウ不開と同根）
                win.Show();
                await win.InitAsync();
                e.NewWindow = win.View.CoreWebView2;
                e.Handled = true;
            }
            catch { e.Handled = false; }
            finally { deferral.Complete(); }
        }
    }

    /// <summary>Bandcamp ログイン専用ウィンドウ（480×720）。</summary>
    internal sealed class LoginWindow : BrowsingWindow
    {
        public LoginWindow(App app) : base(app, "Bandcamp ログイン", 480, 720)
        {
            Loaded += async (_, _) =>
            {
                await InitAsync();
                View.CoreWebView2.Navigate("https://bandcamp.com/login");
            };
        }
    }

    /// <summary>
    /// Spotify OAuth 認証専用ウィンドウ（480×720、shim は注入しない）。
    /// メイン窓のページが accounts.spotify.com へ遷移しようとしたら殻が
    /// 横取りしてここで開く。認可後の戻り先（https://bitplane.info/player/
    /// ?code=…）もこの窓で読み、ページ側の PKCE 交換で同一プロファイルの
    /// localStorage にトークンが保存されたら窓を閉じてメインへ知らせる。
    /// トークン自体は殻では読まない（有無だけを見る）。
    /// </summary>
    internal sealed class SpotifyAuthWindow : BrowsingWindow
    {
        private readonly Action<bool> _onDone;
        private string? _pendingUrl;
        private bool _returning;
        private bool _done;

        public SpotifyAuthWindow(App app, Action<bool> onDone) : base(app, "Spotify ログイン", 480, 720)
        {
            _onDone = onDone;
            Loaded += async (_, _) =>
            {
                await InitAsync();
                View.CoreWebView2.NavigationStarting += OnNavStarting;
                View.CoreWebView2.NavigationCompleted += OnNavCompleted;
                if (_pendingUrl != null)
                {
                    var url = _pendingUrl;
                    _pendingUrl = null;
                    View.CoreWebView2.Navigate(url);
                }
            };
        }

        /// <summary>認可 URL を開く（再ログイン時は同じ窓で開き直す）。</summary>
        public void Start(string authUrl)
        {
            _returning = false;
            _done = false;
            if (View.CoreWebView2 == null) _pendingUrl = authUrl;
            else View.CoreWebView2.Navigate(authUrl);
            if (!IsVisible) Show();
            Activate();
        }

        private void OnNavStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? "";
            // OAuth の戻り（code / error 付きでアプリへ戻る遷移）を検知する。
            // 遷移自体は止めない（ページ側が code を交換してトークンを保存する）
            if (uri.StartsWith(AppConfig.AppUrl, StringComparison.Ordinal) &&
                (uri.Contains("code=") || uri.Contains("error=")))
                _returning = true;
        }

        private async void OnNavCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!_returning || _done) return;
            var core = View.CoreWebView2;
            if (core == null || !(core.Source ?? "").StartsWith(AppConfig.AppOrigin, StringComparison.Ordinal))
                return;
            // トークン保存（PKCE 交換完了）を最大20秒待つ。保存されたら閉じる。
            // error 戻りや交換失敗で保存されない場合は窓を開けたままにし、
            // ページ側のトーストをユーザーが読めるようにする（手で閉じてもらう）
            for (var i = 0; i < 40 && !_done; i++)
            {
                try
                {
                    var json = await core.ExecuteScriptAsync(
                        "localStorage.getItem('" + AppConfig.SpotifyTokenStoreKey + "') ? '1' : ''");
                    if (json == "\"1\"")
                    {
                        _done = true;
                        Close();
                        _onDone(true);
                        return;
                    }
                }
                catch { /* 遷移中は実行できないことがある。そのまま待つ */ }
                await Task.Delay(500);
            }
            if (!_done) _onDone(false);
        }
    }

    /// <summary>
    /// チャレンジ通過用の使い回しウィンドウ（画面外に表示し、実ブラウザとして
    /// JS を実行させて Fastly の指紋検査を通過させる。Electron 版の隠し
    /// BrowserWindow と同じ方式・同じタイムアウト）。
    /// </summary>
    internal sealed class FetchWindow : Window
    {
        private readonly App _app;
        private readonly WebView2 _view;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _warmed;

        public FetchWindow(App app)
        {
            _app = app;
            Title = "Bandcamp";
            Width = 1100;
            Height = 800;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            _view = new WebView2();
            Content = _view;
        }

        public async Task InitAsync()
        {
            // WebView2 は未表示だと初期化が完了しないため、画面外配置のまま
            // 先に表示する（PanelWindow のサブウィンドウ不開と同根）
            if (!IsVisible) Show();
            await _view.EnsureCoreWebView2Async(_app.Env);
            var settings = _view.CoreWebView2.Settings;
            settings.UserAgent = AppConfig.BandcampUserAgent;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            _view.DefaultBackgroundColor = System.Drawing.Color.White;
        }

        public async Task<string> FetchAsync(string url)
        {
            await _gate.WaitAsync();
            try { return await FetchInnerAsync(url); }
            finally { _gate.Release(); }
        }

        private async Task<string> FetchInnerAsync(string url)
        {
            if (!IsVisible) Show(); // 画面外に「表示」して描画・JS を生かす
            var core = _view.CoreWebView2;
            var deadline = DateTime.UtcNow.AddSeconds(60);

            if (!_warmed)
            {
                // 暖機: トップページでチャレンジを先に通過させておく（20秒で見切る）
                var tcs = new TaskCompletionSource<bool>();
                void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e) => tcs.TrySetResult(true);
                core.NavigationCompleted += Handler;
                try
                {
                    core.Navigate(AppConfig.BandcampHome);
                    await Task.WhenAny(tcs.Task, Task.Delay(20000));
                }
                finally { core.NavigationCompleted -= Handler; }
                _warmed = true;
            }

            core.Navigate(url);
            var target = new Uri(url);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                string? html = null;
                try
                {
                    var json = await core.ExecuteScriptAsync("document.documentElement.outerHTML");
                    html = JsonSerializer.Deserialize<string>(json);
                }
                catch { html = null; } // 遷移中は実行できないことがある。そのまま待つ
                if (html == null) continue;
                if (BandcampParsers.IsCaptcha(html)) throw new BcChallengeException();
                if (!BandcampParsers.IsChallenge(html))
                {
                    Uri? here = null;
                    try { here = new Uri(core.Source); } catch { /* 判定不能なら次のポーリングへ */ }
                    if (here != null && here.Host == target.Host && here.AbsolutePath == target.AbsolutePath)
                        return html;
                }
            }
            throw new BcChallengeException();
        }
    }
}
