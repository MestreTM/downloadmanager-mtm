// Botão "Baixar vídeo" sobre cada vídeo da página, só com as qualidades daquele vídeo.
(() => {
  let media = [], version = 0, enabled = false, timer = 0;
  const panels = new Map();         // <video> → painel
  const dismissed = new WeakMap();  // <video> → endereço que o usuário escondeu
  const cache = new WeakMap();

  const t = key => chrome.i18n.getMessage(key);
  const sourceOf = v => v.currentSrc || v.src;
  const bigEnough = v => { const r = v.getBoundingClientRect(); return r.width >= 200 && r.height >= 110; };
  const visible = v => {
    const r = v.getBoundingClientRect();
    return bigEnough(v) && r.bottom > 50 && r.top < innerHeight - 30 && r.right > 0 && r.left < innerWidth && getComputedStyle(v).visibility !== 'hidden';
  };

  // ---------- Qual arquivo pertence a qual vídeo ----------

  // Pedaços de endereço que identificam um vídeo: códigos com números, como "2136795253466095616".
  function tokens(url) {
    let path;
    try { path = decodeURIComponent(new URL(url, location.href).pathname); } catch { return []; }
    return [...path.split('/').map(s => s.replace(/\.\w{2,5}$/, '')).filter(s => s.length >= 8 && /\d/.test(s)), ...(path.match(/\d{7,}/g) || [])];
  }

  function best(items, urls) {
    const wanted = new Set(urls.flatMap(tokens));
    if (!wanted.size) return [];
    const scored = items.map(m => [m, new Set((m.tokens ??= tokens(m.url)).filter(t => wanted.has(t))).size]);
    const top = Math.max(0, ...scored.map(s => s[1]));
    return top ? scored.filter(s => s[1] === top).map(s => s[0]) : [];
  }

  /** Endereços em volta do vídeo, do mais próximo ao mais distante, sem invadir o espaço de outro vídeo. */
  function* around(video) {
    if (video.poster) yield [video.poster];
    let box = video.parentElement;
    for (let i = 0; box && box !== document.body && i < 25; i++, box = box.parentElement) {
      if (box.querySelectorAll('video').length > 1) return;
      yield [...box.querySelectorAll('img[src], a[href]')].slice(0, 60).map(e => e.src || e.href);
      if (box.tagName === 'ARTICLE') return;
    }
  }

  function playlists(video) {
    const length = Number.isFinite(video.duration) ? video.duration : 0;
    const gap = m => Math.abs(m.duration - length);
    const all = media.filter(m => m.kind === 'hls');
    const possible = all.filter(m => !length || !m.duration || gap(m) <= Math.max(2, length * .01));

    for (const urls of around(video)) {
      let found = best(possible, urls);
      if (found.length > 1 && length) found = found.filter(m => gap(m) === Math.min(...found.map(gap)));
      // Mesmo código e mesma duração: é o mesmo vídeo pedido de novo; vale o endereço mais recente.
      if (found.length) return found.every(m => m.duration === found[0].duration) ? found.slice(-1) : found;
    }

    if (length) {
      let same = possible.filter(m => m.duration && gap(m) <= 1);
      const shape = video.videoWidth / video.videoHeight;
      const alike = same.filter(m => m.variants.some(q => q.height && Math.abs(q.width / q.height / shape - 1) < .03));
      if (alike.length) same = alike;
      if (same.length) return same.reverse();
    }
    // Sem nenhuma pista, só é seguro oferecer o que foi encontrado se houver um único vídeo na página.
    if ([...document.querySelectorAll('video')].filter(bigEnough).length > 1) return [];
    return (possible.length ? possible : all).slice(-5).reverse();
  }

  function find(video) {
    const src = sourceOf(video);
    if (!src) return [];
    if (!/^https?:/i.test(src) || /\.m3u8$/i.test(new URL(src).pathname)) {
      const exact = media.find(m => m.url === src);
      return exact ? [exact] : playlists(video);
    }
    const known = url => media.find(m => m.url === url);
    const ext = url => (new URL(url).pathname.match(/\.(mp4|webm|ogv|mov|mkv|m4v)$/i) || [, 'mp4'])[1].toLowerCase();
    // Alguns players listam as qualidades em <source label="720p">.
    const sources = [...video.querySelectorAll('source')].map(s => ({ url: s.src, height: parseInt(s.getAttribute('res') || s.getAttribute('size') || s.getAttribute('label')) || 0 })).filter(s => /^https?:/i.test(s.url) && s.height);
    if (sources.length > 1) return [{ kind: 'video', duration: video.duration, files: sources.sort((a, b) => b.height - a.height).map(s => ({ url: s.url, ext: ext(s.url), height: s.height, size: known(s.url)?.size ?? -1 })) }];
    return [known(src) || { url: src, ext: ext(src), kind: 'video', size: -1 }];
  }

  function options(video) {
    const key = [version, sourceOf(video), video.poster, Math.round(video.duration)].join('|');
    const old = cache.get(video);
    // Sem resultado, tenta de novo de tempos em tempos: a página pode ainda estar montando o que há em volta.
    if (old?.key === key && (old.items.length || Date.now() - old.at < 2500)) return old.items;
    const items = find(video);
    cache.set(video, { key, items, at: Date.now() });
    return items;
  }

  // ---------- Textos ----------

  const size = b => b >= 1073741824 ? (b / 1073741824).toLocaleString(undefined, { maximumFractionDigits: 2 }) + ' GB' : b > 0 ? (b / 1048576).toLocaleString(undefined, { maximumFractionDigits: b < 104857600 ? 1 : 0 }) + ' MB' : '';
  const clock = s => { s = Math.round(s); return (s >= 3600 ? Math.floor(s / 3600) + ':' + String(Math.floor(s / 60) % 60).padStart(2, '0') : Math.floor(s / 60)) + ':' + String(s % 60).padStart(2, '0'); };

  /** Cada linha do menu: qualidade à esquerda, tamanho à direita. */
  function choices(item) {
    if (item.files) return item.files.map(f => ({ label: f.height + 'p', detail: size(f.size), send: f }));
    if (!item.variants?.length) return [{ label: t('video') + (item.kind === 'hls' ? '' : ' ' + item.ext.toUpperCase()), detail: size(item.size), send: item }];
    return item.variants.map(q => {
      const p = Math.min(q.width, q.height);
      const rate = (q.bandwidth / 1e6).toLocaleString(undefined, { maximumFractionDigits: 1 }) + ' Mbps';
      return { label: p ? p + 'p' : rate, detail: q.size > 0 ? '≈ ' + size(q.size) : p ? rate : '', send: { url: item.url, ext: item.ext, size: -1, variantUrl: q.url } };
    });
  }

  /** Nome a partir da publicação em que o vídeo está; numa página com vários, o título da aba não diz nada. */
  function titleOf(video) {
    const post = video.closest('article');
    if (!post) return '';
    const text = s => (post.querySelector(s)?.textContent || '').trim();
    if (/(^|\.)(x|twitter)\.com$/.test(location.hostname)) {
      const link = [...post.querySelectorAll('a[href*="/status/"]')].map(a => a.pathname.match(/^\/(\w+)\/status\/(\d+)/)).find(Boolean);
      if (!link) return '';
      return link[1] + ' - ' + (text('[data-testid="tweetText"], [lang]').replace(/https?:\/\/\S+/g, '').trim() || link[2]);
    }
    return text('h1, h2, h3');
  }

  // ---------- Painel ----------

  function build(video) {
    const host = document.createElement('div');
    host.style.cssText = 'all:initial;position:fixed;z-index:2147483647;top:0;left:0;display:none';
    const root = host.attachShadow({ mode: 'closed' });
    root.innerHTML = `<style>
      :host{color-scheme:light} .wrap{display:flex;flex-direction:column;align-items:flex-end}
      .bar{display:flex;font:600 13px "Segoe UI",sans-serif;border-radius:6px;overflow:hidden;box-shadow:0 2px 8px rgba(0,0,0,.35);background:#1766c9}
      button{all:unset;cursor:pointer;color:#fff;padding:7px 11px;box-sizing:border-box}
      button:hover{background:#0f55ad} button:focus-visible{outline:2px solid #fff;outline-offset:-3px}
      .x{border-left:1px solid rgba(255,255,255,.35);padding:7px 10px}
      .menu{margin-top:4px;min-width:190px;max-height:260px;overflow:auto;background:#fff;border-radius:6px;box-shadow:0 3px 12px rgba(0,0,0,.35);font:13px "Segoe UI",sans-serif;color:#1f2733}
      .menu[hidden]{display:none} .menu button{display:flex;justify-content:space-between;gap:18px;width:100%;color:#1f2733} .menu button:hover{background:#e7f0fb} .menu button:focus-visible{outline-color:#1766c9}
      .menu b{font-weight:600} .menu span{color:#5b6675} .menu div{padding:7px 11px 5px;color:#5b6675;font-size:12px;border-bottom:1px solid #e3e8ee} .menu button+div{border-top:1px solid #e3e8ee}
    </style><div class="wrap"><div class="bar"><button class="go"></button><button class="x">✕</button></div><div class="menu" hidden></div></div>`;
    const panel = { host, go: root.querySelector('.go'), menu: root.querySelector('.menu') };
    panel.go.textContent = '⬇ ' + t('downloadVideo');
    root.querySelector('.x').title = root.querySelector('.x').ariaLabel = t('hide');
    panel.go.addEventListener('click', e => { e.stopPropagation(); if (e.isTrusted) choose(video, panel); });
    root.querySelector('.x').addEventListener('click', e => { e.stopPropagation(); dismissed.set(video, sourceOf(video)); place(); });
    document.documentElement.append(host);
    panels.set(video, panel);
    return panel;
  }

  function choose(video, panel) {
    if (!panel.menu.hidden) { panel.menu.hidden = true; return; }
    const items = options(video), lists = items.map(choices);
    if (lists.length === 1 && lists[0].length === 1) { send(video, panel, lists[0][0].send); return; }
    panel.menu.replaceChildren(...items.flatMap((item, i) => {
      const head = document.createElement('div');
      head.textContent = (items.length > 1 ? `${t('video')} ${i + 1}` : t('chooseQuality')) + (item.duration > 0 ? ' · ' + clock(item.duration) : '');
      return [head, ...lists[i].map(c => {
        const b = document.createElement('button'), label = document.createElement('b'), detail = document.createElement('span');
        label.textContent = c.label;
        detail.textContent = c.detail;
        b.append(label, detail);
        b.addEventListener('click', e => { e.stopPropagation(); if (e.isTrusted) send(video, panel, c.send); });
        return b;
      })];
    }));
    panel.menu.hidden = false;
    place();
  }

  async function send(video, { go, menu }, m) {
    menu.hidden = true;
    go.textContent = t('sending');
    const ok = await chrome.runtime.sendMessage({ type: 'download-media', url: m.url, ext: m.ext, size: m.size, variantUrl: m.variantUrl, title: titleOf(video) }).catch(() => false);
    go.textContent = ok ? '✓ ' + t('sentToApp') : t('sendFailed');
    setTimeout(() => { go.textContent = '⬇ ' + t('downloadVideo'); }, 2500);
  }

  function place() {
    if (!chrome.runtime?.id) { stop(); return; } // extensão atualizada ou removida
    const shown = [];
    if (enabled) {
      const area = v => v.clientWidth * v.clientHeight;
      for (const v of [...document.querySelectorAll('video')].filter(v => dismissed.get(v) !== sourceOf(v) && visible(v)).sort((a, b) => area(b) - area(a))) {
        const r = v.getBoundingClientRect(), x = r.left + r.width / 2, y = r.top + r.height / 2;
        // Players que empilham dois <video> no mesmo lugar ganham um botão só.
        if (shown.length < 8 && !shown.some(s => x > s.r.left && x < s.r.right && y > s.r.top && y < s.r.bottom) && options(v).length) shown.push({ v, r });
      }
    }
    for (const [v, p] of panels) if (!shown.some(s => s.v === v)) { p.host.remove(); panels.delete(v); }

    const full = document.fullscreenElement;
    for (const { v, r } of shown) {
      const { host } = panels.get(v) || build(v);
      // Em tela cheia só aparecem elementos dentro do elemento em tela cheia.
      const parent = full && !(full instanceof HTMLVideoElement) && full.contains(v) ? full : document.documentElement;
      if (host.parentNode !== parent) parent.append(host);
      host.style.display = 'block';
      host.style.left = Math.max(4, Math.min(innerWidth, r.right) - host.offsetWidth - 10) + 'px';
      host.style.top = Math.max(4, r.top + 10) + 'px';
    }
  }

  function stop() { clearInterval(timer); for (const p of panels.values()) p.host.remove(); panels.clear(); }

  async function refresh() {
    const state = await chrome.runtime.sendMessage({ type: 'get-media' }).catch(() => null);
    enabled = !!state?.show;
    media = state?.items || [];
    version++;
    if (enabled && !timer) {
      timer = setInterval(place, 700);
      addEventListener('scroll', place, { passive: true, capture: true });
      addEventListener('resize', place, { passive: true });
      addEventListener('pointerdown', e => { for (const p of panels.values()) if (e.target !== p.host) p.menu.hidden = true; }, { passive: true, capture: true });
    }
    place();
  }

  chrome.runtime.onMessage.addListener(m => { if (m?.type === 'media-changed') refresh(); });
  refresh();
})();
