using System;
using System.Threading;

namespace BitplaneRobotI
{
    /// <summary>
    /// エントリポイント。二重起動の防止（Electron 版 0.5.2〜 と同等）:
    /// 名前付き Mutex が取れなかったプロセスは、名前付きイベントで既存
    /// プロセスに「窓を出せ」と合図して即終了する。既存プロセス側は
    /// App がイベントを待ち受けてトレイから復帰させる。
    /// </summary>
    internal static class Program
    {
        internal const string ShowEventName = "BitplaneRobotI.CSharpShell.ShowWindow";
        private static Mutex? _mutex;

        [STAThread]
        private static void Main()
        {
            _mutex = new Mutex(initiallyOwned: true, "BitplaneRobotI.CSharpShell.SingleInstance", out var createdNew);
            if (!createdNew)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                    ev.Set();
                }
                catch { /* 既存プロセスが起動途中なら合図は捨てる */ }
                return;
            }

            var app = new App();
            app.Run();
        }
    }
}
