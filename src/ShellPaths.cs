using System;
using System.IO;
using System.Text.Json;

namespace BitplaneRobotI
{
    /// <summary>
    /// アプリデータの置き場所と「版スタンプ」の管理。
    ///
    /// キャッシュの確定的管理（C# 殻の設計の柱）:
    /// - WebView2 のユーザーデータフォルダ（UDF）は殻のバージョンごとに分ける
    ///   （例: %LOCALAPPDATA%\BitplaneRobotI\WebView2\shell-1.0.0\）。
    /// - 起動時に shell-state.json のスタンプと現行バージョンを照合し、ズレて
    ///   いれば旧フォルダは使わず、新しいフォルダで環境を作る。旧フォルダは
    ///   その場で trash-* へ改名し、削除はベストエフォートで行う。
    /// - これにより、Service Worker の作法に依存せず「版の混在」が構造的に
    ///   起きない。代償として、殻のバージョンが上がるたびにプロファイル
    ///   （IndexedDB・Bandcamp ログイン Cookie）は初期化される。
    /// - トレイのバルーン表示済みフラグは UDF の外（ルート）に置き、
    ///   バージョンをまたいで保持する（Electron 版の tray-state.json と同等）。
    /// </summary>
    internal static class ShellPaths
    {
        public static string ShellVersion =>
            typeof(ShellPaths).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        public static string AppDataRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "BitplaneRobotI");

        private static string StateFile => Path.Combine(AppDataRoot, "shell-state.json");
        private static string WebView2Root => Path.Combine(AppDataRoot, "WebView2");

        internal sealed class State
        {
            public string ShellVersion { get; set; } = "";
            public string UserDataDirName { get; set; } = "";
            public bool TrayBalloonShown { get; set; }
            // メインウィンドウの位置と正方形時の一辺（DIP）。16:9（YouTube
            // 動画表示）は一時的な形なので保存しない。未保存（初回）は null。
            public double? MainLeft { get; set; }
            public double? MainTop { get; set; }
            public double? MainSquareSize { get; set; }
        }

        private static State _state = new State();
        public static State Current => _state;

        public static string UserDataDirNameFor(string version) =>
            "shell-" + string.Join("_", version.Split(Path.GetInvalidFileNameChars()));

        /// <summary>
        /// 起動時に1回だけ呼ぶ。スタンプを照合し、使用する UDF の絶対パスを返す。
        /// </summary>
        public static string PrepareUserDataFolder()
        {
            Directory.CreateDirectory(AppDataRoot);
            Directory.CreateDirectory(WebView2Root);
            _state = Load();

            var desired = UserDataDirNameFor(ShellVersion);
            if (_state.ShellVersion != ShellVersion || _state.UserDataDirName != desired)
            {
                // 版がズレた: 旧フォルダは使わない。改名して退避し、消せる分は消す。
                var oldName = _state.UserDataDirName;
                if (!string.IsNullOrEmpty(oldName) && oldName != desired)
                {
                    var oldPath = Path.Combine(WebView2Root, oldName);
                    try
                    {
                        if (Directory.Exists(oldPath))
                        {
                            var trash = Path.Combine(WebView2Root,
                                "trash-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + oldName);
                            Directory.Move(oldPath, trash);
                        }
                    }
                    catch { /* ロック等で動かせなくても起動は止めない（次回また試す） */ }
                }
                _state.ShellVersion = ShellVersion;
                _state.UserDataDirName = desired;
                Save();
            }

            CleanupTrash();
            var udf = Path.Combine(WebView2Root, desired);
            Directory.CreateDirectory(udf);
            return udf;
        }

        private static void CleanupTrash()
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(WebView2Root, "trash-*"))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { /* 次回に回す */ }
                }
            }
            catch { /* フォルダが無い等は無視 */ }
        }

        private static State Load()
        {
            try
            {
                if (File.Exists(StateFile))
                {
                    var s = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile));
                    if (s != null) return s;
                }
            }
            catch { /* 壊れていたら初回扱い */ }
            return new State();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppDataRoot);
                File.WriteAllText(StateFile, JsonSerializer.Serialize(_state));
            }
            catch { /* 書けなくても致命的ではない */ }
        }
    }
}
