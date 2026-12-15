using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace BitplaneRobotI
{
    /// <summary>
    /// メインウィンドウ。Electron 版 createWindow の相当:
    /// - 通常は正方形（320〜700、既定 640）、YouTube 動画表示中は 16:9
    ///   （ページ側の windowControls.setAspect 通知で切り替える）。
    ///   最大化・フルスクリーン不可
    /// - × は終了せずトレイへ格納（本当の終了はトレイメニューからのみ）
    /// - 移動・リサイズ中はパネル子ウィンドウを隠し、確定後に再配置して出す
    /// - リサイズ後にコンテンツが目標アスペクトでなければ揃える補正
    /// </summary>
    internal sealed class MainWindow : FramelessWebWindow
    {
        private bool _videoMode;
        protected override bool Square => !_videoMode;
        protected override double AspectRatio => _videoMode ? 16.0 / 9.0 : 1.0;
        protected override bool BlockMaximize => true;
        protected override int MinDip => AppConfig.MinSize;
        protected override int MaxDip => AppConfig.MaxSize;
        protected override int MinHeightDip => _videoMode ? AppConfig.VideoMinHeight : AppConfig.MinSize;
        protected override int MaxHeightDip => _videoMode ? AppConfig.VideoMaxHeight : AppConfig.MaxSize;
        protected override bool AllowPanelOpen => true;

        private readonly DispatcherTimer _settleTimer;
        private readonly DispatcherTimer _squareTimer;
        private readonly DispatcherTimer _saveTimer;
        private bool _forceClose;
        private (double w, double h, double target)? _snapGuard;

        internal bool PanelWasOpenBeforeTrayHide { get; set; }

        public MainWindow(App app) : base(app, "Bitplane Robot I")
        {
            // 起動時は常に正方形。保存済みがあればその一辺と位置を復元し、
            // 無ければ既定サイズで画面中央。16:9 のまま終了していても、
            // 保存されるのは正方形時の一辺（幅基準）だけなので正方形で開く。
            var saved = ShellPaths.Current;
            var size = saved.MainSquareSize is { } s && !double.IsNaN(s)
                ? Math.Max(AppConfig.MinSize, Math.Min(AppConfig.MaxSize, s))
                : AppConfig.DefaultSize;
            Width = size;
            Height = size;
            MinWidth = AppConfig.MinSize;
            MinHeight = AppConfig.MinSize;
            MaxWidth = AppConfig.MaxSize;
            MaxHeight = AppConfig.MaxSize;
            if (saved.MainLeft is { } left && saved.MainTop is { } top &&
                !double.IsNaN(left) && !double.IsNaN(top))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                // モニタ構成が変わっていても画面外に置き去りにしない
                Left = Math.Max(SystemParameters.VirtualScreenLeft,
                    Math.Min(SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - size, left));
                Top = Math.Max(SystemParameters.VirtualScreenTop,
                    Math.Min(SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - size, top));
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            _settleTimer = MakeDebounceTimer(200, () => App.PanelWin?.Settle());
            _squareTimer = MakeDebounceTimer(150, EnforceAspectContent);
            _saveTimer = MakeDebounceTimer(500, SaveBounds);

            Loaded += async (_, _) =>
            {
                await InitWebViewAsync();
                View.CoreWebView2.Navigate(AppConfig.AppUrl);
            };
            LocationChanged += OnMovedOrResized;
            SizeChanged += OnMovedOrResized;
            StateChanged += OnStateChanged;
        }

        // 止めてから Start し直すデバウンス用タイマー（発火時に自分を止める）
        private static DispatcherTimer MakeDebounceTimer(int milliseconds, Action onTick)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
            timer.Tick += (_, _) => { timer.Stop(); onTick(); };
            return timer;
        }

        private void OnMovedOrResized(object? sender, EventArgs e)
        {
            _saveTimer.Stop();
            _saveTimer.Start();
            var panel = App.PanelWin;
            if (panel == null) return;
            if (WindowState == WindowState.Minimized) return;
            panel.HideForDrag();
            panel.Follow();
            _settleTimer.Stop();
            _settleTimer.Start();
            if (sender == this && e is SizeChangedEventArgs) { _squareTimer.Stop(); _squareTimer.Start(); }
        }

        private void OnStateChanged(object? sender, EventArgs e)
        {
            if (WindowState == WindowState.Normal)
            {
                // 最小化から戻ったら、隠したままのパネルを出し直す
                App.PanelWin?.Settle();
            }
        }

        /// <summary>
        /// ページ側からの形状切替（YouTube 動画表示=16:9 / それ以外=正方形）。
        /// 幅は保ったまま高さだけを変え、中心がずれないよう位置を補正して
        /// 作業領域内に収める。同じ形状への通知は無視する。
        /// </summary>
        /// <summary>
        /// 起動・再読み込み時は強制的に1:1（2026-12-15 お兄ちゃん指示）。
        /// YouTube動画の16:9のまま再起動・再読み込みしても正方形へ戻す。
        /// 辺は現在の幅（保存される正方形時の一辺）をクランプして使う。
        /// </summary>
        protected override void OnAppNavigation()
        {
            if (_videoMode) { SetAspect(false); return; }
            if (WindowState != WindowState.Normal) return;
            var size = Math.Max(AppConfig.MinSize, Math.Min(AppConfig.MaxSize, Width));
            if (Math.Abs(Width - size) > 0.5 || Math.Abs(Height - size) > 0.5)
            {
                Width = size;
                Height = size;
            }
        }

        public void SetAspect(bool video)
        {
            if (_videoMode == video) return;
            _videoMode = video;
            MinHeight = MinHeightDip;
            MaxHeight = MaxHeightDip;
            if (WindowState != WindowState.Normal) return;
            var w = Math.Max(AppConfig.MinSize, Math.Min(AppConfig.MaxSize, Width));
            var h = w / AspectRatio;
            var cx = Left + Width / 2;
            var cy = Top + Height / 2;
            Width = w;
            Height = h;
            var wa = SystemParameters.WorkArea;
            Left = Math.Max(wa.Left, Math.Min(wa.Right - w, cx - w / 2));
            Top = Math.Max(wa.Top, Math.Min(wa.Bottom - h, cy - h / 2));
        }

        // コンテンツ領域のアスペクト補正（Electron 版 enforceSquareContent の
        // 相当を 16:9 にも一般化）。フレームレスのため通常は起きないが、
        // DPI 丸め等の保険として残す。
        private void EnforceAspectContent()
        {
            var w = View.ActualWidth;
            var h = View.ActualHeight;
            if (w <= 0 || h <= 0) return;
            var targetH = w / AspectRatio;
            if (Math.Abs(h - targetH) <= 1 && w <= AppConfig.MaxSize) { _snapGuard = null; return; }
            var cw = Math.Max(AppConfig.MinSize, Math.Min(AppConfig.MaxSize, w));
            var ch = cw / AspectRatio;
            if (_snapGuard is { } g && g.target == ch && g.w == w && g.h == h) return;
            Width = cw + (Width - w);
            Height = ch + (Height - h);
            _snapGuard = (View.ActualWidth, View.ActualHeight, ch);
        }

        /// <summary>
        /// 位置と正方形時の一辺を保存する。16:9 表示中は幅を一辺とし、
        /// 位置は中心が保たれるよう正方形時の左上へ換算して保存する
        /// （次回起動・復元は常に正方形のため）。
        /// </summary>
        private void SaveBounds()
        {
            if (WindowState != WindowState.Normal) return;
            if (double.IsNaN(Width) || double.IsNaN(Height) ||
                double.IsNaN(Left) || double.IsNaN(Top) || Width <= 0 || Height <= 0) return;
            var size = Math.Max(AppConfig.MinSize, Math.Min(AppConfig.MaxSize, Width));
            var state = ShellPaths.Current;
            state.MainSquareSize = size;
            state.MainLeft = Left;
            state.MainTop = Top - (size - Height) / 2;
            ShellPaths.Save();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            SaveBounds();
            if (!App.IsQuitting && !_forceClose)
            {
                // × はトレイ格納（Electron 版 0.5.2〜 の仕様）
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnClosing(e);
        }

        public void HideToTray()
        {
            SaveBounds();
            var panel = App.PanelWin;
            PanelWasOpenBeforeTrayHide = panel != null && panel.IsOpen;
            panel?.HideForTray();
            Hide();
            App.OnMainHiddenToTray();
        }

        public void RestoreFromTray()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            if (PanelWasOpenBeforeTrayHide)
                App.PanelWin?.RestoreAfterTray();
            PanelWasOpenBeforeTrayHide = false;
        }

        /// <summary>トレイの「終了」から呼ばれる、横取りしない閉じ方。</summary>
        public void ForceClose()
        {
            _forceClose = true;
            Close();
        }
    }
}
