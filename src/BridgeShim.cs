namespace BitplaneRobotI
{
    /// <summary>
    /// ページへ注入する shim（AddScriptToExecuteOnDocumentCreated で全ナビゲーションに先行実行）。
    ///
    /// 役割は Electron 版 preload.js + main.js の注入群と 1:1 対応:
    /// - window.bandcampSession / appShell / panelWindow / windowControls を
    ///   **同じ名前・同じ形** で定義する（実処理は chrome.webview.postMessage
    ///   経由でネイティブ側 ShellBridge が受ける）。
    /// - index.html / panel.html の UA 判定（/Electron\// → html.is-electron）の代替:
    ///   ページ側スクリプトより前に走るため、ここで is-electron クラスを付ける
    ///   （UA の偽装はしない）。これで上部 40px のドラッグ帯ぶんのレイアウトが
    ///   Electron 版と揃う。
    /// - ドラッグ帯 div（Electron 版と同寸法、右 88px はボタン領域。
    ///   z-index=90: ページ側 #dragBand（--z-dragband=6、v46 で常時化）が
    ///   上に重なると pointerdown を食われ、app-region 打ち消しと相まって
    ///   ドラッグが死ぬため、ページ側の全レイヤ（トースト50）より上に置く。
    ///   最小化／閉じる（z-index=100）はこの帯の右外なので競合しない）。
    ///   ドラッグそのものは pointerdown をネイティブへ渡し、OS のウィンドウ移動
    ///   （WM_NCLBUTTONDOWN / HTCAPTION）で行う＝帯は透明なヒット面でしかない。
    /// - リサイズ辺ストリップ（四辺6px・四隅14px、z-index=95）: WindowChrome 化で
    ///   リサイズ境界がクライアント内側へ移り WebView2 に食われて効かなくなった
    ///   ため、ドラッグ帯と同じ方式で辺も受ける（shell.resize → HTLEFT 等）。
    ///   ドラッグ帯（90）より上＝上端6pxはリサイズ、残り34pxが移動。最小化／閉じる
    ///   （100）より下＝右上隅はボタン優先（ホバー時のみボタンが受ける）。
    /// - Bandcamp 埋め込み表示中（上部にタイトル／buy / share リンクがある）は
    ///   html.csharp-bc-embed を付け、ドラッグ帯を中央だけに狭めて左右のリンクを
    ///   空け、最小化／閉じるを右下へ逃がす（上に余白は作らない。2026-12-13）。
    ///   設定／検索が開いている間は通常配置に戻す（パネル開放中は維持。
    ///   ページ側 #dragBand の中央寄せ＋パネル透過と三点セットで上部バーを空ける）。
    /// - 自作の最小化／閉じるボタン（Electron 版 injectWindowControls の複製。
    ///   id だけ csharp- 接頭辞に変更）。
    /// - フォルダのドラッグ＆ドロップ保存（Electron 版 injectFolderDrop の複製）。
    /// - body { -webkit-app-region: drag } の打ち消し（Electron 版と同じ保険。
    ///   WebView2 が app-region を解釈する環境でも全体がドラッグ領域にならず、
    ///   ファイルドロップがページへ届く）。
    ///
    /// 注入先はアプリ origin のトップフレームだけに限定する（iframe 内の
    /// Bandcamp 埋め込み等にはブリッジを渡さない）。
    /// </summary>
    internal static class BridgeShim
    {
        public const string Script = @"
(() => {
  'use strict';
  var APP_PREFIX = 'https://bitplane.info/';
  try { if (location.href.indexOf(APP_PREFIX) !== 0) return; } catch (e) { return; }
  if (window.top !== window.self) return;
  if (window.__brCsharpShell) return;
  window.__brCsharpShell = true;
  try { document.documentElement.classList.add('is-electron'); } catch (e) {}

  var wv = window.chrome && window.chrome.webview;
  var seq = 0;
  var pending = new Map();
  if (wv && wv.addEventListener) {
    wv.addEventListener('message', function (ev) {
      var m = ev.data;
      if (typeof m === 'string') { try { m = JSON.parse(m); } catch (e) { return; } }
      if (!m || m.__shellRpc !== 1 || m.id == null) return;
      var p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      if (m.ok) p.resolve(m.result);
      else p.reject(new Error(m.error || 'shell error'));
    });
  }
  function post(obj) { if (wv) wv.postMessage(JSON.stringify(obj)); }
  function call(ns, method, args) {
    return new Promise(function (resolve, reject) {
      var id = ++seq;
      pending.set(id, { resolve: resolve, reject: reject });
      post({ __shellRpc: 1, id: id, ns: ns, method: method, args: args || [] });
    });
  }
  function send(ns, method, args) { post({ __shellRpc: 1, ns: ns, method: method, args: args || [] }); }

  window.windowControls = {
    minimize: function () { send('windowControls', 'minimize'); },
    close: function () { send('windowControls', 'close'); },
    // YouTube 動画表示=16:9 / ジャケ表示・通常=正方形へウィンドウをリサイズ
    setAspect: function (mode) { send('windowControls', 'setAspect', [mode]); }
  };
  window.panelWindow = {
    open: function (id, ctx) { send('panelWindow', 'open', [id, ctx]); }
  };
  window.appShell = {
    hardReload: function () { send('appShell', 'hardReload'); }
  };
  window.bandcampSession = {
    openLogin: function () { send('bandcampSession', 'openLogin'); },
    loginState: function () { return call('bandcampSession', 'loginState'); },
    owns: function (kind, id) { return call('bandcampSession', 'owns', [kind, id]); },
    resolveUrl: function (url) { return call('bandcampSession', 'resolveUrl', [url]); },
    search: function (q) { return call('bandcampSession', 'search', [q]); },
    fetchMusicPage: function (url) { return call('bandcampSession', 'fetchMusicPage', [url]); }
  };

  function installUi() {
    if (!document.body) return;
    if (!document.getElementById('csharp-appregion-fix')) {
      var st = document.createElement('style');
      st.id = 'csharp-appregion-fix';
      st.textContent = '* { -webkit-app-region: no-drag !important; }';
      (document.head || document.body).appendChild(st);
    }
    if (!document.getElementById('csharp-drag-strip')) {
      var strip = document.createElement('div');
      strip.id = 'csharp-drag-strip';
      strip.style.cssText = 'position:fixed;top:0;left:0;right:88px;height:40px;z-index:90;';
      strip.addEventListener('pointerdown', function (e) {
        if (e.button !== 0) return;
        send('shell', 'drag');
      });
      document.body.appendChild(strip);
    }
    if (!document.getElementById('csharp-resize-edges')) {
      var edges = document.createElement('div');
      edges.id = 'csharp-resize-edges';
      // [辺, cssText, cursor]。辺6px（ResizeBorderThickness と同寸）、隅14px
      var zones = [
        ['top',         'top:0;left:14px;right:14px;height:6px;',        'ns-resize'],
        ['bottom',      'bottom:0;left:14px;right:14px;height:6px;',     'ns-resize'],
        ['left',        'left:0;top:14px;bottom:14px;width:6px;',        'ew-resize'],
        ['right',       'right:0;top:14px;bottom:14px;width:6px;',       'ew-resize'],
        ['topleft',     'top:0;left:0;width:14px;height:14px;',          'nwse-resize'],
        ['topright',    'top:0;right:0;width:14px;height:14px;',         'nesw-resize'],
        ['bottomleft',  'bottom:0;left:0;width:14px;height:14px;',       'nesw-resize'],
        ['bottomright', 'bottom:0;right:0;width:14px;height:14px;',      'nwse-resize']
      ];
      zones.forEach(function (z) {
        var d = document.createElement('div');
        d.dataset.edge = z[0];
        d.style.cssText = 'position:fixed;z-index:95;touch-action:none;cursor:' + z[2] + ';' + z[1];
        d.addEventListener('pointerdown', function (e) {
          if (e.button !== 0) return;
          e.preventDefault();
          send('shell', 'resize', [z[0]]);
        });
        edges.appendChild(d);
      });
      document.body.appendChild(edges);
    }
    if (!document.getElementById('csharp-window-controls-style')) {
      var st2 = document.createElement('style');
      st2.id = 'csharp-window-controls-style';
      st2.textContent = [
        '#csharp-window-controls {',
        '  position: fixed; top: 0; right: 0; z-index: 100;',
        '  display: flex;',
        '  opacity: 0; pointer-events: none;',
        '  transition: opacity .28s ease;',
        '}',
        'body:hover #csharp-window-controls,',
        '#csharp-window-controls:focus-within {',
        '  opacity: 1; pointer-events: auto;',
        '}',
        '#csharp-window-controls button {',
        '  width: 44px; height: 40px; padding: 0; margin: 0;',
        '  display: flex; align-items: center; justify-content: center;',
        '  background: transparent; border: 0; cursor: pointer;',
        '  color: #fff;',
        '}',
        '#csharp-window-controls button svg {',
        '  display: block;',
        '  filter: drop-shadow(0 1px 2px rgba(0,0,0,.85)) drop-shadow(0 0 3px rgba(0,0,0,.45));',
        '}',
        '#csharp-window-controls button:hover { background: rgba(0,0,0,.4); }',
        '#csharp-btn-close:hover { background: rgba(232,17,35,.85); }',
        '#csharp-window-controls button:focus-visible {',
        '  outline: 2px solid #fff; outline-offset: -2px;',
        '}',
        // Bandcamp 埋め込み表示中: 上部リンク（左タイトル／右 buy・share）を空ける。
        // ドラッグ帯は中央だけ（左右は最低 120px / 140px 空ける＝小さい窓でも
        // buy / share が押せ、中央 60px 程度はドラッグ面として残る）。
        // 最小化／閉じるは右下へ（下部中央アイコン・左下の再生ボタンとは競合しない）。
        'html.csharp-bc-embed #csharp-drag-strip {',
        '  left: max(120px, 32%) !important;',
        '  right: max(140px, 32%) !important;',
        '  cursor: grab;',
        '}',
        'html.csharp-bc-embed #csharp-window-controls {',
        '  top: auto; bottom: 0;',
        '  background: rgba(0,0,0,.35);',
        '  border-top-left-radius: 8px;',
        '}'
      ].join('\n');
      (document.head || document.body).appendChild(st2);
    }
    if (!document.getElementById('csharp-window-controls')) {
      var box = document.createElement('div');
      box.id = 'csharp-window-controls';
      var mk = function (id, label, path, vb, w) {
        var b = document.createElement('button');
        b.id = id;
        b.type = 'button';
        b.title = label;
        b.setAttribute('aria-label', label);
        b.innerHTML = '<svg viewBox=""' + vb + '"" width=""' + w + '"" aria-hidden=""true""><path fill=""currentColor"" d=""' + path + '""/></svg>';
        return b;
      };
      var minBtn = mk('csharp-btn-minimize', '最小化',
        'M432 256c0 17.7-14.3 32-32 32L48 288c-17.7 0-32-14.3-32-32s14.3-32 32-32l352 0c17.7 0 32 14.3 32 32z',
        '0 0 448 512', 15);
      var closeBtn = mk('csharp-btn-close', '閉じる',
        'M342.6 150.6c12.5-12.5 12.5-32.8 0-45.3s-32.8-12.5-45.3 0L192 210.7 86.6 105.4c-12.5-12.5-32.8-12.5-45.3 0s-12.5 32.8 0 45.3L146.7 256 41.4 361.4c-12.5 12.5-12.5 32.8 0 45.3s32.8 12.5 45.3 0L192 301.3 297.4 406.6c12.5 12.5 32.8 12.5 45.3 0s12.5-32.8 0-45.3L237.3 256 342.6 150.6z',
        '0 0 384 512', 14);
      minBtn.addEventListener('click', function () {
        try { if (window.windowControls) window.windowControls.minimize(); } catch (e) {}
      });
      closeBtn.addEventListener('click', function () {
        try { if (window.windowControls) window.windowControls.close(); } catch (e) {}
      });
      box.appendChild(minBtn);
      box.appendChild(closeBtn);
      document.body.appendChild(box);
    }
    installBcEmbedWatch();
    installFolderDrop();
  }

  // Bandcamp 埋め込み（#embed iframe）が前面に出ている間だけ
  // html.csharp-bc-embed を付ける。設定／検索が開いたら通常配置へ戻す。
  // パネル（メインペイン）が開いている間も維持する: パネルは空き領域の
  // クリックを埋め込みへ透過させる作り（control.css）なので、帯を全幅に
  // 戻すと上部バーの download / share が再び押せなくなる
  // （2026-12-13 実機動画）。
  function installBcEmbedWatch() {
    if (window.__csharpBcEmbedWatch) return;
    window.__csharpBcEmbedWatch = true;
    var sync = function () {
      var active = false;
      try {
        var f = document.getElementById('embed');
        var settings = document.getElementById('settings');
        var search = document.getElementById('searchPane');
        active = !!f && !f.hidden &&
          (f.getAttribute('src') || '').toLowerCase().indexOf('bandcamp.com/embeddedplayer/') >= 0 &&
          !(settings && !settings.hidden) &&
          !(search && !search.hidden);
      } catch (e) { active = false; }
      document.documentElement.classList.toggle('csharp-bc-embed', active);
    };
    sync();
    try {
      var mo = new MutationObserver(sync);
      mo.observe(document.documentElement, {
        subtree: true, childList: true,
        attributes: true, attributeFilter: ['hidden', 'src', 'class']
      });
    } catch (e) {}
  }

  // フォルダのドラッグ＆ドロップ（Electron 版 injectFolderDrop の複製）。
  // ドロップされたディレクトリハンドルを PWA 自身の保存形式
  // （IndexedDB ""squareplayer"" / store ""kv"" / key ""rootHandle""）で保存し、
  // ページを再読込する。本体には一切手を入れない。
  function installFolderDrop() {
    if (window.__csharpFolderDropInstalled) return;
    window.__csharpFolderDropInstalled = true;
    try {
      var noart = document.getElementById('noart');
      if (noart && !document.getElementById('csharp-drop-hint')) {
        var hint = document.createElement('div');
        hint.id = 'csharp-drop-hint';
        hint.textContent = 'または、音楽フォルダをこのウィンドウへドラッグ＆ドロップ';
        hint.style.cssText = 'margin-top:10px;font-size:12px;opacity:0.7;';
        noart.appendChild(hint);
      }
    } catch (e) {}
    var hasFiles = function (e) {
      try { return !!e.dataTransfer && Array.from(e.dataTransfer.types || []).indexOf('Files') >= 0; }
      catch (err) { return false; }
    };
    var allowDrop = function (e) {
      if (!hasFiles(e)) return;
      e.preventDefault();
      try { e.dataTransfer.dropEffect = 'copy'; } catch (err) {}
    };
    window.addEventListener('dragenter', allowDrop, true);
    window.addEventListener('dragover', allowDrop, true);
    window.addEventListener('drop', async function (e) {
      if (!hasFiles(e)) return;
      e.preventDefault();
      try {
        var dirHandle = null;
        for (var i = 0; i < e.dataTransfer.items.length; i++) {
          var item = e.dataTransfer.items[i];
          if (item.kind !== 'file' || typeof item.getAsFileSystemHandle !== 'function') continue;
          var h = await item.getAsFileSystemHandle().catch(function () { return null; });
          if (h && h.kind === 'directory') { dirHandle = h; break; }
        }
        if (!dirHandle) return;
        var db = await new Promise(function (res, rej) {
          var r = indexedDB.open('squareplayer');
          r.onsuccess = function () { res(r.result); };
          r.onerror = function () { rej(r.error); };
        });
        if (!db.objectStoreNames.contains('kv')) { console.log('[Bitplane Robot I] folder drop: kv store not ready, ignored'); return; }
        await new Promise(function (res, rej) {
          var tx = db.transaction('kv', 'readwrite');
          tx.objectStore('kv').put(dirHandle, 'rootHandle');
          tx.oncomplete = res; tx.onerror = function () { rej(tx.error); };
        });
        console.log('[Bitplane Robot I] folder drop: saved rootHandle = ' + dirHandle.name + ', reloading');
        location.reload();
      } catch (err) {
        console.log('[Bitplane Robot I] folder drop failed: ' + (err && err.name) + ': ' + (err && err.message));
      }
    });
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', installUi);
  else installUi();
})();
";
    }
}
