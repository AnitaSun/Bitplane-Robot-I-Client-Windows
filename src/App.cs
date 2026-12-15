using System;
using System.Threading;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace BitplaneRobotI
{
    /// <summary>
    /// アプリ全体の指揮: WebView2 環境（全ウィンドウで共有＝セッション共有）、
    /// メイン／パネルウィンドウ、トレイ、Bandcamp サービスの生成と終了処理。
    /// </summary>
    internal class App : Application
    {
        public CoreWebView2Environment? Env { get; private set; }
        public BandcampService Bandcamp { get; private set; } = null!;
        public MainWindow? MainWin { get; private set; }
        public PanelWindow? PanelWin { get; private set; }

        private SpotifyAuthWindow? _spotifyAuthWin;
        private TrayManager? _tray;
        private EventWaitHandle? _showEvent;
        private bool _showListenerRunning;
        internal bool IsQuitting { get; private set; }

        internal bool DevToolsEnabled =>
            Environment.GetEnvironmentVariable("BITPLANE_SHELL_DEVTOOLS") == "1";

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var userDataFolder = ShellPaths.PrepareUserDataFolder();
            try
            {
                Env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder,
                    options: new CoreWebView2EnvironmentOptions
                    {
                        // MusicKit の play() はスクリプト起点のため、
                        // Chromium の autoplay ポリシーで無音・停止になる
                        // （2026-12-15 実機: playbackState=4 stopped）。
                        AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required",
                    });
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "WebView2 ランタイムを初期化できませんでした。\n" +
                    "Microsoft Edge WebView2 Runtime（Windows 11 には標準搭載）が必要です。\n\n" + ex.Message,
                    "Bitplane Robot I", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
                return;
            }

            Bandcamp = new BandcampService(this);
            _tray = new TrayManager(this);
            MainWin = new MainWindow(this);
            MainWin.Show();
            StartShowListener();
        }

        // 二重起動側からの「窓を出せ」合図を受けてトレイから復帰する。
        private void StartShowListener()
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            _showListenerRunning = true;
            var t = new Thread(() =>
            {
                while (_showListenerRunning)
                {
                    try
                    {
                        if (_showEvent.WaitOne(500))
                            Dispatcher.Invoke(ShowMainFromTray);
                    }
                    catch { break; }
                }
            }) { IsBackground = true, Name = "SingleInstanceListener" };
            t.Start();
        }

        public void ShowMainFromTray()
        {
            if (MainWin == null) return;
            MainWin.RestoreFromTray();
        }

        public void OnMainHiddenToTray()
        {
            _tray?.OnHiddenToTray();
        }

        // ---- パネルウィンドウ（App が単一インスタンスを管理する） ----

        public void OpenPanel(string id, PanelContext ctx)
        {
            if (MainWin == null) return;
            if (PanelWin != null)
            {
                PanelWin.OpenOrRefresh(id, ctx, focus: true);
                return;
            }
            var win = new PanelWindow(this);
            PanelWin = win;
            win.Closed += (_, _) => { if (PanelWin == win) PanelWin = null; };
            win.OpenOrRefresh(id, ctx, focus: true);
        }

        /// <summary>
        /// Spotify OAuth 認証ウィンドウを開く（単一インスタンス）。
        /// 完了したらメイン窓の検索表示を再描画させる（トークンは同一
        /// プロファイルの localStorage に保存済みで、ページ側は描画の
        /// たびに読み直すため、input イベント1回でログイン済み表示になる）。
        /// </summary>
        public void OpenSpotifyAuth(string authUrl)
        {
            if (_spotifyAuthWin == null)
            {
                var win = new SpotifyAuthWindow(this, ok =>
                {
                    if (MainWin == null) return;
                    MainWin.Activate();
                    try
                    {
                        _ = MainWin.View.CoreWebView2?.ExecuteScriptAsync(
                            "try{var i=document.getElementById('searchInput');" +
                            "if(i)i.dispatchEvent(new Event('input',{bubbles:true}));}catch(e){}");
                    }
                    catch { /* 遷移中などは捨てる */ }
                });
                _spotifyAuthWin = win;
                win.Closed += (_, _) => { if (_spotifyAuthWin == win) _spotifyAuthWin = null; };
                win.Show();
            }
            _spotifyAuthWin.Start(authUrl);
        }

        /// <summary>本当の終了（トレイメニュー「終了」からのみ）。</summary>
        public void Quit()
        {
            if (IsQuitting) return;
            IsQuitting = true;
            _showListenerRunning = false;
            try { _showEvent?.Set(); } catch { }
            try { PanelWin?.Close(); } catch { }
            try { _spotifyAuthWin?.Close(); } catch { }
            try { if (MainWin != null) { MainWin.ForceClose(); } } catch { }
            try { Bandcamp?.Dispose(); } catch { }
            try { _tray?.Dispose(); } catch { }
            Shutdown();
        }
    }

    /// <summary>パネルへ渡す文脈（Electron 版 sanitizePanelCtx と同じ規則）。</summary>
    internal sealed class PanelContext
    {
        public string Artist = "";
        public string Album = "";
        public string Track = "";

        public static PanelContext Sanitize(string? artist, string? album, string? track) => new PanelContext
        {
            Artist = Cut(artist),
            Album = Cut(album),
            Track = Cut(track),
        };

        private static string Cut(string? s) =>
            string.IsNullOrEmpty(s) ? "" : (s!.Length > 300 ? s.Substring(0, 300) : s);

        public string KeyOf(string id) => string.Join("|", id, Artist, Album, Track);

        /// <summary>Electron 版 panelUrl と同じ: APP_URL + "panel.html?panel=…"。</summary>
        public string BuildUrl(string appUrl, string id)
        {
            var url = appUrl + "panel.html?panel=" + Uri.EscapeDataString(id);
            void Add(string name, string value)
            {
                if (value.Length > 0) url += "&" + name + "=" + Uri.EscapeDataString(value);
            }
            Add("artist", Artist);
            Add("album", Album);
            Add("track", Track);
            return url;
        }
    }
}
