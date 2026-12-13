using System;
using System.Windows.Forms;

namespace BitplaneRobotI
{
    /// <summary>
    /// タスクトレイ常駐（Electron 版 0.5.2〜 の仕様）:
    /// - 左クリックでメインウィンドウを復帰
    /// - 右クリックメニュー: 「Bitplane Robot I を開く」／「終了」
    /// - 初めてトレイに格納したときだけバルーンで知らせる。表示済みフラグは
    ///   shell-state.json（UDF の外）に永続化し、再起動後も「1回だけ」を守る
    /// </summary>
    internal sealed class TrayManager : IDisposable
    {
        private readonly App _app;
        private readonly NotifyIcon _icon;

        public TrayManager(App app)
        {
            _app = app;
            _icon = new NotifyIcon
            {
                Icon = IconHelper.LoadTrayIcon() ?? System.Drawing.SystemIcons.Application,
                Text = "Bitplane Robot I",
                Visible = true,
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Bitplane Robot I を開く", null, (_, _) => _app.ShowMainFromTray());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("終了", null, (_, _) => _app.Quit());
            _icon.ContextMenuStrip = menu;
            _icon.Click += (_, e) =>
            {
                if (e is MouseEventArgs me && me.Button == MouseButtons.Left)
                    _app.ShowMainFromTray();
            };
        }

        public void OnHiddenToTray()
        {
            if (ShellPaths.Current.TrayBalloonShown) return;
            ShellPaths.Current.TrayBalloonShown = true;
            ShellPaths.Save();
            try
            {
                _icon.ShowBalloonTip(5000, "Bitplane Robot I",
                    "閉じてもトレイで動いています。終了するにはトレイアイコンを右クリックして「終了」を選んでください。",
                    ToolTipIcon.None);
            }
            catch { /* バルーンが出ない環境では静かに諦める */ }
        }

        public void Dispose()
        {
            try { _icon.Visible = false; _icon.Dispose(); } catch { }
        }
    }
}
