namespace BitplaneRobotI
{
    /// <summary>Electron 版 main.js の定数と対応する殻の基本値。</summary>
    internal static class AppConfig
    {
        public const string AppUrl = "https://bitplane.info/player/";
        public const string AppOrigin = "https://bitplane.info/";
        // Spotify OAuth の認可エンドポイント。殻内では外部ブラウザへ飛ばさず
        // 認証専用ウィンドウで受ける（allowlist はこの origin のみ）
        public const string SpotifyAuthOrigin = "https://accounts.spotify.com/";
        // Apple Music（MusicKit JS）authorize のポップアップ origin。
        // authorize 窓は document.referrer と window.opener への postMessage
        // 前提で動くため、外部ブラウザへ逃がすと両方を失い
        // authorize.music.apple.com/error（接続に問題があります）になる。
        // 殻内のポップアップウィンドウで opener 関係を保って受ける。
        public const string AppleAuthOrigin = "https://authorize.music.apple.com/";
        // ページ側 spotify.js の TOKEN_STORE と同じキー（認証完了の検知用）
        public const string SpotifyTokenStoreKey = "squareplayer.spotify.tokens";

        public const int MinSize = 320;      // メインウィンドウ一辺の下限
        public const int MaxSize = 700;      // メインウィンドウ一辺の上限
        public const int DefaultSize = 640;  // 初回起動時のウィンドウ一辺
        // YouTube 動画表示（16:9）時の高さ範囲。幅は正方形時と同じ 320〜700 で、
        // 高さは幅×9/16（320→180、700→393.75）になる
        public const int VideoMinHeight = 180;
        public const int VideoMaxHeight = 394;

        public const int PanelWidth = 400;
        public const int PanelMinWidth = 280;
        public const int PanelMinHeight = 320;

        public static readonly string[] PanelIds = { "buy", "artist", "comments", "media", "discography" };

        // Bandcamp 取得用の UA（Electron 版 BC_UA と同じ文字列）
        public const string BandcampUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
        public const string BandcampHome = "https://bandcamp.com/";
    }
}
