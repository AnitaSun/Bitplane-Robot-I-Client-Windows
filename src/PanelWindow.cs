using System;
using System.Windows;
using System.Windows.Forms;

namespace BitplaneRobotI
{
    /// <summary>
    /// サイドパネル子ウィンドウ。Electron 版の panel window の運用を踏襲:
    /// - 単一インスタンス。別パネル／別文脈で開き直したら同じ窓の中身を差し替える
    /// - 配置はメインの右隣→左隣→作業領域内へ寄せる。高さはメインに同期
    /// - メインのドラッグ中は隠し（「ニューーン」対策）、確定時に正しい位置へ
    ///   アクティブ化せずに出し直す
    /// - 位置計算は物理ピクセル（Win32 RECT）で行い、DPI 変換の誤差を避ける
    /// </summary>
    internal sealed class PanelWindow : FramelessWebWindow
    {
        protected override int MinDip => AppConfig.PanelMinWidth;
        protected override int MinHeightDip => AppConfig.PanelMinHeight;

        private string _panelKey = "";
        private bool _hiddenByDrag;
        private bool _hiddenByTray;
        private bool _ready;
        private bool _initializing;
        private (string id, PanelContext ctx, bool focus)? _pending;

        public bool IsOpen => _ready && !_hiddenByTray;

        public PanelWindow(App app) : base(app, "Bitplane Robot I — パネル")
        {
            Width = AppConfig.PanelWidth;
            Height = AppConfig.DefaultSize;
            MinWidth = AppConfig.PanelMinWidth;
            MinHeight = AppConfig.PanelMinHeight;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        public async void OpenOrRefresh(string id, PanelContext ctx, bool focus)
        {
            var key = ctx.KeyOf(id);
            if (!_ready)
            {
                // 初期化中の再要求は最新だけ覚えて、初期化完了時にそちらを開く
                _pending = (id, ctx, focus);
                if (_initializing) return;
                _initializing = true;
                try
                {
                    // 【重要】Show() が先。WebView2（WPF）はコントロールが
                    // 表示されるまで初期化を遅延させるため、未表示のまま
                    // EnsureCoreWebView2Async を await すると永遠に返らず、
                    // Show() に到達できない（サブウィンドウが開かない原因。
                    // メイン／ログイン等の他ウィンドウは Loaded 内で初期化
                    // しているため無事だった）。位置はメインの右隣を仮置きし、
                    // 初期化後に Place() で物理ピクセル単位に確定させる。
                    var main = App.MainWin;
                    if (main != null)
                    {
                        Left = main.Left + main.Width;
                        Top = main.Top;
                        Height = main.Height;
                    }
                    Show();
                    await InitWebViewAsync();
                    _ready = true;
                    var req = _pending ?? (id, ctx, focus);
                    _pending = null;
                    _panelKey = req.ctx.KeyOf(req.id);
                    View.CoreWebView2.Navigate(req.ctx.BuildUrl(AppConfig.AppUrl, req.id));
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Place();
                    if (!NativeVisible) NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_SHOW);
                    if (req.focus) Activate();
                }
                catch
                {
                    // 初期化に失敗したら窓を閉じて次回要求で作り直せるようにする
                    // （async void の例外でアプリごと落ちるのを防ぐ）
                    _ready = false;
                    _pending = null;
                    try { Close(); } catch { }
                }
                finally { _initializing = false; }
                return;
            }
            if (_panelKey != key)
            {
                _panelKey = key;
                View.CoreWebView2.Navigate(ctx.BuildUrl(AppConfig.AppUrl, id));
            }
            _hiddenByDrag = false;
            _hiddenByTray = false;
            // 【重要】表示状態は WPF の IsVisible では判定できない。ドラッグ／
            // トレイ格納時の非表示は ShowWindow(SW_HIDE) で行っており、WPF の
            // Visibility / IsVisible は Visible のまま残るため、!IsVisible を
            // 条件に Show() しても（Show() 自体も）二度と出てこない。最小化
            // されたままの場合も同様。開く要求が来たら、状態によらず必ず
            // ネイティブ側で出し直す（2026-12-13 実機報告: 何アルバムも
            // 開閉していると、ある時期からパネルが出なくなる）。
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Place();
            if (!IsVisible) Show();
            if (PanelHwnd != IntPtr.Zero && !NativeMethods.IsWindowVisible(PanelHwnd))
                NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_SHOW);
            if (focus) Activate();
        }

        private IntPtr PanelHwnd => Hwnd;

        private bool TryGetRects(out NativeMethods.RECT main, out NativeMethods.RECT panel, out NativeMethods.RECT work)
        {
            main = default; panel = default; work = default;
            var mainWin = App.MainWin;
            if (mainWin == null || mainWin.Hwnd == IntPtr.Zero || PanelHwnd == IntPtr.Zero) return false;
            if (!NativeMethods.GetWindowRect(mainWin.Hwnd, out main)) return false;
            if (!NativeMethods.GetWindowRect(PanelHwnd, out panel)) return false;
            var screen = Screen.FromHandle(mainWin.Hwnd);
            var wa = screen.WorkingArea;
            work = new NativeMethods.RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
            return true;
        }

        private string _side = "right";

        // 配置計算の前提（準備完了・矩形取得可・メインが最小化でない）
        private bool TryGetPlacement(
            out NativeMethods.RECT main, out NativeMethods.RECT panel, out NativeMethods.RECT work)
        {
            main = default; panel = default; work = default;
            if (!_ready) return false;
            if (!TryGetRects(out main, out panel, out work)) return false;
            return App.MainWin?.WindowState != WindowState.Minimized;
        }

        /// <summary>確定配置: 側の決定と高さ同期を含む完全な再配置。</summary>
        public void Place()
        {
            if (!TryGetPlacement(out var mb, out var pb, out var wa)) return;
            var cw = pb.Right - pb.Left;
            var side = "right";
            var x = mb.Right;
            if (x + cw > wa.Right) { side = "left"; x = mb.Left - cw; }
            if (x < wa.Left) x = Math.Max(wa.Left, wa.Right - cw);
            _side = side;
            NativeMethods.SetWindowPos(PanelHwnd, IntPtr.Zero, x, mb.Top, cw, mb.Bottom - mb.Top,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        /// <summary>ドラッグ中の追従: 幅・高さには触らず位置だけ動かす。</summary>
        public void Follow()
        {
            if (!TryGetPlacement(out var mb, out var pb, out _)) return;
            var cw = pb.Right - pb.Left;
            var x = _side == "left" ? mb.Left - cw : mb.Right;
            NativeMethods.SetWindowPos(PanelHwnd, IntPtr.Zero, x, mb.Top, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        // ネイティブ側の実表示状態。WPF の IsVisible は ShowWindow(SW_HIDE)
        // 後も true のまま残るため、表示判定にはこちらを使う。
        private bool NativeVisible =>
            PanelHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(PanelHwnd);

        public void HideForDrag()
        {
            if (_hiddenByDrag || !_ready) return;
            if (!NativeVisible) return;
            NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_HIDE);
            _hiddenByDrag = true;
        }

        /// <summary>ドラッグ確定時: 確定配置して、隠していたら出し直す（非アクティブで）。</summary>
        public void Settle()
        {
            if (!_ready) return;
            Place();
            if (!_hiddenByDrag) return;
            if (App.MainWin == null || App.MainWin.WindowState == WindowState.Minimized) return;
            if (!App.MainWin.IsVisible) return; // トレイ格納中は出さない
            _hiddenByDrag = false;
            if (!NativeVisible) NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }

        public void HideForTray()
        {
            if (!_ready) return;
            _hiddenByTray = true;
            if (NativeVisible) NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_HIDE);
        }

        public void RestoreAfterTray()
        {
            if (!_ready) return;
            _hiddenByTray = false;
            _hiddenByDrag = false;
            Place();
            if (!NativeVisible) NativeMethods.ShowWindow(PanelHwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }
    }
}
