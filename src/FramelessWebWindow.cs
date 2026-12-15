using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BitplaneRobotI
{
    /// <summary>
    /// フレームレス WebView2 ウィンドウの基底。Electron 版 BrowserWindow の
    /// 共通挙動を担う:
    /// - frame: false 相当（WindowStyle=None + WindowChrome でキャプション高さ0。
    ///   上端の白い帯を出さない。影は GlassFrameThickness 下辺1px で出す）
    /// - 背景 #0b0b0c（読込中も真っ白にしない）
    /// - メイン用: アスペクト比の強制（通常は正方形、YouTube 動画表示中は
    ///   16:9。WM_SIZING でのライブ補正＋WM_GETMINMAXINFO でのクランプ＋
    ///   最大化の抑止）
    /// - shim の注入（AddScriptToExecuteOnDocumentCreated）とブリッジの接続
    /// - アプリ外への遷移・ポップアップは既定ブラウザで開く
    /// </summary>
    internal class FramelessWebWindow : Window
    {
        protected readonly App App;
        public WebView2 View { get; }
        private ShellBridge? _bridge;

        protected virtual bool Square => false;
        /// <summary>強制する幅/高さ比。0 なら自由（パネル等）。</summary>
        protected virtual double AspectRatio => Square ? 1.0 : 0;
        protected virtual int MaxHeightDip => MaxDip;
        protected virtual bool BlockMaximize => false;
        protected virtual int MinDip => 0;
        protected virtual int MaxDip => 0;
        protected virtual bool AllowPanelOpen => false;
        /// <summary>アプリ本体URLへの遷移（起動・再読み込み）時に呼ばれる。</summary>
        protected virtual void OnAppNavigation() { }

        private const int WmszLeft = 1, WmszRight = 2, WmszTop = 3, WmszTopLeft = 4,
                          WmszTopRight = 5, WmszBottom = 6, WmszBottomLeft = 7, WmszBottomRight = 8;

        protected FramelessWebWindow(App app, string title)
        {
            App = app;
            Title = title;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            Background = new SolidColorBrush(Color.FromRgb(0x0b, 0x0b, 0x0c));
            // 上端の白い帯を殺す（2026-12-13 実機指摘）: WindowStyle=None だけだと
            // リサイズ枠／キャプションの残りが白く見えることがあるため、
            // WindowChrome でキャプション高さ0・Aero ボタン無し・角丸なしにし、
            // ガラス拡張は下辺1pxだけ（影用）にする。ドラッグ移動は shim の
            // 帯（shell.drag → HTCAPTION）、最小化／閉じるは shim の自作ボタン。
            // リサイズは WindowChrome 化で境界がクライアント内側へ移り、
            // 全面を覆う WebView2 がマウスを食って ResizeBorderThickness の
            // ヒット領域には届かないため、shim の辺ストリップ
            // （shell.resize → HTLEFT 等）で受ける（殻 1.1.2）
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0, 0, 0, 1),
                UseAeroCaptionButtons = false,
                CornerRadius = new CornerRadius(0),
            });
            Icon = IconHelper.LoadWindowIcon();
            View = new WebView2();
            // WebView2 初期化前から背景を暗くしておく（白フラッシュ／白帯防止）
            View.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0b, 0x0b, 0x0c);
            Content = View;
            SourceInitialized += OnSourceInitialized;
        }

        public IntPtr Hwnd => new WindowInteropHelper(this).Handle;

        protected double DpiScale
        {
            get
            {
                var dpi = Hwnd != IntPtr.Zero ? NativeMethods.GetDpiForWindow(Hwnd) : 0;
                return dpi > 0 ? dpi / 96.0 : (PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0);
            }
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            // キャプション／枠の色をアプリ背景（#0b0b0c）と同色に固定し、
            // 上端に白い帯が残らないようにする（旧 OS では属性が無く失敗するだけ）。
            // 以前の全面ガラス拡張（margins -1）は上端の白帯の一因になり得るため
            // 廃止し、影は WindowChrome の GlassFrameThickness（下辺1px）に任せる
            try
            {
                var bg = 0x000c0b0b; // COLORREF (0x00BBGGRR) で #0b0b0c
                foreach (var (attr, value) in new[]
                {
                    (NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, 1),
                    (NativeMethods.DWMWA_CAPTION_COLOR, bg),
                    (NativeMethods.DWMWA_BORDER_COLOR, bg),
                })
                {
                    var v = value;
                    NativeMethods.DwmSetWindowAttribute(Hwnd, attr, ref v, sizeof(int));
                }
            }
            catch { /* 色が固定できない環境でも動作は続ける */ }

            var src = (HwndSource)PresentationSource.FromVisual(this);
            src?.AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case NativeMethods.WM_GETMINMAXINFO:
                {
                    var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    var scale = DpiScale;
                    if (MinDip > 0)
                    {
                        mmi.ptMinTrackSize.X = (int)Math.Round(MinDip * scale);
                        mmi.ptMinTrackSize.Y = (int)Math.Round((Square ? MinDip : MinHeightDip) * scale);
                    }
                    if (MaxDip > 0)
                    {
                        mmi.ptMaxTrackSize.X = (int)Math.Round(MaxDip * scale);
                        mmi.ptMaxTrackSize.Y = (int)Math.Round(MaxHeightDip * scale);
                    }
                    Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
                    handled = true;
                    return IntPtr.Zero;
                }
                case NativeMethods.WM_SIZING when AspectRatio > 0:
                {
                    // アスペクト比のライブ強制（正方形=1、YouTube 動画=16/9）
                    var rect = Marshal.PtrToStructure<NativeMethods.RECT>(lParam);
                    var scale = DpiScale;
                    var minPx = (int)Math.Round(AppConfig.MinSize * scale);
                    var maxPx = (int)Math.Round(AppConfig.MaxSize * scale);
                    var edge = (int)wParam;
                    var w = rect.Right - rect.Left;
                    var h = rect.Bottom - rect.Top;
                    // 上下辺ドラッグは高さ主導、それ以外は幅主導で相手を決める
                    var width = edge == WmszTop || edge == WmszBottom
                        ? (int)Math.Round(h * AspectRatio) : w;
                    width = Math.Max(minPx, Math.Min(maxPx, width));
                    var height = (int)Math.Round(width / AspectRatio);
                    var centerX = (rect.Left + rect.Right) / 2;
                    var centerY = (rect.Top + rect.Bottom) / 2;
                    switch (edge)
                    {
                        case WmszLeft:
                            rect.Left = rect.Right - width; rect.Top = centerY - height / 2; rect.Bottom = rect.Top + height; break;
                        case WmszRight:
                            rect.Right = rect.Left + width; rect.Top = centerY - height / 2; rect.Bottom = rect.Top + height; break;
                        case WmszTop:
                            rect.Top = rect.Bottom - height; rect.Left = centerX - width / 2; rect.Right = rect.Left + width; break;
                        case WmszBottom:
                            rect.Bottom = rect.Top + height; rect.Left = centerX - width / 2; rect.Right = rect.Left + width; break;
                        case WmszTopLeft:
                            rect.Left = rect.Right - width; rect.Top = rect.Bottom - height; break;
                        case WmszTopRight:
                            rect.Right = rect.Left + width; rect.Top = rect.Bottom - height; break;
                        case WmszBottomLeft:
                            rect.Left = rect.Right - width; rect.Bottom = rect.Top + height; break;
                        case WmszBottomRight:
                            rect.Right = rect.Left + width; rect.Bottom = rect.Top + height; break;
                    }
                    Marshal.StructureToPtr(rect, lParam, fDeleteOld: true);
                    handled = true;
                    return IntPtr.Zero;
                }
                case NativeMethods.WM_SYSCOMMAND when BlockMaximize:
                {
                    if ((wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_MAXIMIZE)
                    {
                        handled = true;
                        return IntPtr.Zero;
                    }
                    break;
                }
            }
            return IntPtr.Zero;
        }

        protected virtual int MinHeightDip => MinDip;

        public async Task InitWebViewAsync()
        {
            await View.EnsureCoreWebView2Async(App.Env);
            var core = View.CoreWebView2;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = App.DevToolsEnabled;
            // Ctrl+R / F5 等のブラウザアクセラレータは Electron 版でも効く
            // （バージョン混在時の手動の逃げ道）ため、あえて無効化しない。
            settings.AreBrowserAcceleratorKeysEnabled = true;
            View.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0b, 0x0b, 0x0c);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeShim.Script);
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            _bridge = new ShellBridge(App, this, View, AllowPanelOpen);
            _bridge.Attach();
        }

        private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? "";
            if (uri.StartsWith(AppConfig.AppOrigin, StringComparison.Ordinal)) { OnAppNavigation(); return; }
            if (uri == "about:blank") return;
            e.Cancel = true;
            // Spotify OAuth は外部ブラウザへ飛ばさず、認証専用ウィンドウで
            // 受ける（戻りの code を同一プロファイルの localStorage 経由で
            // メインへ渡すため。Bandcamp ログイン窓と同じ方式）
            if (uri.StartsWith(AppConfig.SpotifyAuthOrigin, StringComparison.Ordinal))
            {
                App.OpenSpotifyAuth(uri);
                return;
            }
            OpenExternal(uri);
        }

        private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            var uri = e.Uri ?? "";
            if (uri.StartsWith(AppConfig.AppleAuthOrigin, StringComparison.Ordinal)
                || uri.Length == 0 || uri == "about:blank")
            {
                // MusicKit authorize のポップアップは about:blank で開いてから
                // authorize.music.apple.com へ遷移することがある（2026-12-15
                // 実機: 窓が出ず authorize が決着しなかった）。空・about:blank
                // も横取りせず既定ポップアップに委ねる。
                // MusicKit authorize は opener への postMessage ハンドシェイク
                // 前提。外部ブラウザへ逃がすとエラー画面になる。
                // e.NewWindow で自前ポップアップに紐付ける方式（1.1.7）でも
                // 実機で「Problem Connecting」になった。WebView2 既定の
                // ポップアップに任せるのが MusicKit JS in WebView2 の実証済み
                // 方式（NewWindowRequested を処理しない）なので、ここでは
                // 横取りせず既定動作に委ねる。
                e.Handled = false;
                return;
            }
            e.Handled = true;
            if (uri.StartsWith(AppConfig.AppOrigin, StringComparison.Ordinal))
            {
                // 同一オリジンのポップアップは素の殻ウィンドウで開く
                // （Electron 版の window.open 'allow' の簡易相当）。
                var win = new PlainWebWindow(App, uri);
                win.Show();
            }
            else if (uri.StartsWith(AppConfig.SpotifyAuthOrigin, StringComparison.Ordinal))
            {
                App.OpenSpotifyAuth(uri);
            }
            else
            {
                OpenExternal(uri);
            }
        }

        private static void OpenExternal(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return;
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch { /* 開けなくてもアプリは止めない */ }
        }
    }

    /// <summary>同一オリジンのポップアップ用の素のウィンドウ。</summary>
    internal sealed class PlainWebWindow : FramelessWebWindow
    {
        public PlainWebWindow(App app, string url) : base(app, "Bitplane Robot I")
        {
            Width = 720;
            Height = 720;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Loaded += async (_, _) =>
            {
                await InitWebViewAsync();
                View.CoreWebView2.Navigate(url);
            };
        }
    }

    internal static class IconHelper
    {
        public static System.Drawing.Icon? LoadTrayIcon()
        {
            try
            {
                return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "");
            }
            catch { return null; }
        }

        public static System.Windows.Media.ImageSource? LoadWindowIcon()
        {
            try
            {
                var ico = LoadTrayIcon();
                if (ico == null) return null;
                using var bmp = ico.ToBitmap();
                var hbitmap = bmp.GetHbitmap();
                return System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                    hbitmap, IntPtr.Zero, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            }
            catch { return null; }
        }
    }
}
