// Extensão do MDM: entrega ao programa os downloads, links e vídeos do navegador.
const HOST = 'com.mestre.mdm';
const DEFAULTS = { capture: true, videoPanel: true, minSizeKB: 200, extensions: [], excludedSites: [] };

// ---------- Conversa com o programa ----------

async function send(message) {
  const reply = await chrome.runtime.sendNativeMessage(HOST, message);
  if (reply?.config) await chrome.storage.local.set({ config: { ...DEFAULTS, ...reply.config } });
  return reply;
}

async function settings() {
  const { enabled, config } = await chrome.storage.local.get({ enabled: true, config: DEFAULTS });
  return { enabled, ...config };
}

function notify(message) {
  chrome.notifications.create({ type: 'basic', iconUrl: 'icons/128.png', title: 'Mestre Download Manager', message });
}

const isWeb = url => /^(https?|ftps?):\/\//i.test(url || '');
const hostOf = url => { try { return new URL(url).hostname.toLowerCase(); } catch { return ''; } };
const inSites = (host, sites) => sites.some(s => host === s || host.endsWith('.' + s));

async function cookiesFor(...urls) {
  const found = new Map();
  for (const url of new Set(urls.filter(u => /^https?:/i.test(u || '')))) {
    for (const c of await chrome.cookies.getAll({ url })) {
      found.set([c.domain, c.path, c.name].join('|'), { name: c.name, value: c.value, domain: c.domain, path: c.path, secure: c.secure, hostOnly: c.hostOnly, expires: c.expirationDate ?? null });
    }
  }
  return [...found.values()];
}

async function describe({ url, originalUrl, referrer, fileName, size, auto, variantUrl }) {
  return {
    url, originalUrl: originalUrl && originalUrl !== url ? originalUrl : null, referrer: referrer || null, fileName: fileName || null,
    size: size > 0 ? size : -1, userAgent: navigator.userAgent, cookies: await cookiesFor(url, originalUrl), auto: !!auto, variantUrl: variantUrl || null,
  };
}

/** Pedido explícito do usuário (menu, vídeo, painel). Avisa se o programa não responder. */
async function download(info) {
  try {
    const reply = await send({ type: 'download', download: await describe(info) });
    if (reply?.ok) return true;
    notify(reply?.error || 'O MDM não aceitou este link.');
  } catch { notify('Não consegui falar com o MDM. Verifique se o programa está instalado.'); }
  return false;
}

// ---------- Captura automática ----------

// Downloads gerados por formulário (POST) não podem ser repetidos fora do navegador.
const posts = new Map();

chrome.webRequest.onBeforeRequest.addListener(d => {
  if (d.type === 'main_frame') clearMedia(d.tabId);
  if (d.method === 'POST') {
    posts.set(d.url, Date.now());
    if (posts.size > 50) posts.delete(posts.keys().next().value);
  } else posts.delete(d.url);
}, { urls: ['<all_urls>'], types: ['main_frame', 'sub_frame'] });

chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  // Enquanto suggest() não é chamado o navegador espera; em qualquer falha ele segue sozinho.
  // O limite de tempo cobre uma ponte travada: o download nunca fica preso esperando o MDM.
  const limit = new Promise(resolve => setTimeout(resolve, 28000));
  Promise.race([takeOver(item), limit]).catch(e => console.warn('MDM:', e)).finally(() => suggest());
  return true;
});

async function takeOver(item) {
  const url = item.finalUrl || item.url;
  if (item.byExtensionId || item.incognito || !isWeb(url) || posts.has(url)) return;
  if (!(await chrome.storage.local.get({ enabled: true })).enabled) return;

  await send({ type: 'ping' }); // traz as opções atuais do programa (sem abri-lo)
  const s = await settings();
  const fileName = (item.filename || '').split(/[\\/]/).pop();
  const extension = fileName.includes('.') ? fileName.split('.').pop().toLowerCase() : '';
  const size = Math.max(item.fileSize || -1, item.totalBytes || -1);
  if (!s.capture || !s.extensions.includes(extension)) return;
  if (size > 0 && size < s.minSizeKB * 1024) return;
  if ([url, item.url, item.referrer].some(u => u && inSites(hostOf(u), s.excludedSites))) return;

  const reply = await send({ type: 'download', download: await describe({ url, originalUrl: item.url, referrer: item.referrer, fileName, size, auto: true }) });
  if (!reply?.ok) return;
  await chrome.downloads.cancel(item.id).catch(() => {});
  await chrome.downloads.erase({ id: item.id }).catch(() => {});
}

// ---------- Vídeos e áudios da página ----------

const MEDIA_EXT = { 'video/mp4': 'mp4', 'video/webm': 'webm', 'video/ogg': 'ogv', 'video/quicktime': 'mov', 'video/x-matroska': 'mkv', 'audio/mpeg': 'mp3', 'audio/mp4': 'm4a', 'audio/ogg': 'ogg', 'audio/wav': 'wav', 'audio/webm': 'weba', 'audio/aac': 'aac', 'audio/flac': 'flac' };
// Sites cujos termos proíbem baixar e que separam áudio e imagem.
const NO_VIDEO = ['youtube.com', 'googlevideo.com', 'youtube-nocookie.com'];
let mediaQueue = Promise.resolve();

const mediaKey = tabId => 'media:' + tabId;
const mediaOf = async tabId => (await chrome.storage.session.get(mediaKey(tabId)))[mediaKey(tabId)] || { items: [], hidden: [] };

function editMedia(tabId, change) {
  // Fila única: duas respostas simultâneas não podem sobrescrever a lista uma da outra.
  mediaQueue = mediaQueue.then(async () => {
    const media = await mediaOf(tabId);
    if (!change(media)) return;
    await chrome.storage.session.set({ [mediaKey(tabId)]: media });
    chrome.action.setBadgeBackgroundColor({ color: '#1766C9' });
    chrome.action.setBadgeText({ tabId, text: media.items.length ? String(media.items.length) : '' }).catch(() => {});
    chrome.tabs.sendMessage(tabId, { type: 'media-changed' }).catch(() => {});
  }).catch(e => console.warn('MDM:', e));
  return mediaQueue;
}

const clearMedia = tabId => tabId >= 0 && editMedia(tabId, m => { const had = m.items.length + m.hidden.length; m.items = []; m.hidden = []; return had; });

chrome.tabs.onRemoved.addListener(tabId => chrome.storage.session.remove(mediaKey(tabId)));

chrome.webRequest.onHeadersReceived.addListener(d => { inspect(d); }, { urls: ['http://*/*', 'https://*/*'], types: ['media', 'xmlhttprequest', 'other'] }, ['responseHeaders']);

function inspect(d) {
  if (d.tabId < 0 || d.statusCode < 200 || d.statusCode > 206) return;
  const header = name => d.responseHeaders.find(h => h.name.toLowerCase() === name)?.value || '';
  const mime = header('content-type').split(';')[0].trim().toLowerCase();
  const path = new URL(d.url).pathname.toLowerCase();
  if (inSites(hostOf(d.url), NO_VIDEO) || inSites(hostOf(d.initiator), NO_VIDEO)) return;

  if (mime.includes('mpegurl') || path.endsWith('.m3u8')) { inspectPlaylist(d); return; }
  // Trechos soltos buscados por script (MSE/DASH) não são arquivos completos; só vale o que a tag de mídia pediu.
  if (d.type !== 'media' || !/^(video|audio)\//.test(mime) || mime === 'video/mp2t') return;
  const size = Number(header('content-range').split('/')[1]) || Number(header('content-length')) || -1;
  if (size > 0 && size < 300 * 1024) return;
  addMedia(d.tabId, { url: d.url, frameId: d.frameId, kind: mime.startsWith('audio') ? 'audio' : 'video', ext: MEDIA_EXT[mime] || path.split('.').pop().slice(0, 5) || 'mp4', size });
}

const attributes = line => Object.fromEntries([...line.matchAll(/([A-Z0-9-]+)=("[^"]*"|[^,]*)/g)].map(m => [m[1], m[2].replace(/"/g, '')]));
const resolve = (url, base) => { try { return new URL(url, base).href; } catch { return ''; } };
const getText = async url => { const r = await fetch(url, { credentials: 'include' }); if (!r.ok) throw Error('HTTP ' + r.status); return r.text(); };
const playlistLength = text => [...text.matchAll(/^#EXTINF:([\d.]+)/gm)].reduce((sum, m) => sum + Number(m[1]), 0);

/** Qualidades de uma playlist principal, da maior para a menor. */
function variantsOf(text, base) {
  const lines = text.split(/\r?\n/).map(l => l.trim()).filter(Boolean), found = new Map();
  lines.forEach((line, i) => {
    if (!line.startsWith('#EXT-X-STREAM-INF:')) return;
    const next = lines.slice(i + 1).find(l => !l.startsWith('#')), a = attributes(line), url = next && resolve(next, base);
    if (!url || found.has(url)) return;
    const [width, height] = (a.RESOLUTION || '0x0').split('x').map(Number);
    found.set(url, { url, width, height, bandwidth: Number(a.BANDWIDTH) || 0, average: Number(a['AVERAGE-BANDWIDTH']) || 0 });
  });
  return [...found.values()].sort((a, b) => b.height - a.height || b.bandwidth - a.bandwidth);
}

const inspecting = new Set();

async function inspectPlaylist(d) {
  const media = await mediaOf(d.tabId), job = d.tabId + ' ' + d.url;
  if (inspecting.has(job) || media.hidden.includes(d.url) || media.items.some(i => i.url === d.url)) return;
  inspecting.add(job);
  try {
    let text = await getText(d.url);
    if (!text.includes('#EXTM3U')) return;
    const variants = variantsOf(text, d.url);
    // As playlists de cada qualidade já estão dentro da principal: não aparecem separadas.
    const children = variants.length ? [...variants.map(v => v.url), ...[...text.matchAll(/URI="([^"]+)"/g)].map(m => resolve(m[1], d.url))] : [];
    // A duração está nas playlists de qualidade. É ela que ajuda a ligar a lista ao vídeo certo da página.
    if (variants.length) text = await getText(variants.at(-1).url).catch(() => '');
    if (text && !text.includes('#EXT-X-ENDLIST')) { if (children.length) addMedia(d.tabId, null, children); return; } // ao vivo
    const duration = playlistLength(text);
    for (const v of variants) v.size = v.average && duration ? Math.round(v.average * duration / 8) : -1;
    await addMedia(d.tabId, { url: d.url, frameId: d.frameId, kind: 'hls', ext: 'mp4', size: -1, duration, variants }, children);
  } catch (e) { console.warn('MDM:', e); } finally { inspecting.delete(job); }
}

function addMedia(tabId, item, hidden = []) {
  return editMedia(tabId, m => {
    // Páginas que nunca recarregam, como um feed, acumulam muitos vídeos; os antigos continuam úteis ao rolar de volta.
    m.hidden = [...new Set([...m.hidden, ...hidden])].slice(-3000);
    m.items = m.items.filter(i => !m.hidden.includes(i.url));
    if (item && !m.hidden.includes(item.url) && !m.items.some(i => i.url === item.url)) m.items = [...m.items, item].slice(-150);
    return true;
  });
}

const mediaName = (title, ext) => ([...(title || 'video').replace(/^\(\d+\+?\)\s*/, '').replace(/[\\/:*?"<>|\u0000-\u001f]+/g, ' ').replace(/\s+/g, ' ').trim()].slice(0, 100).join('').trim() || 'video') + '.' + ext;

// ---------- Vários links ----------

async function batch(tab, frameId, onlySelection) {
  const [{ result: links }] = await chrome.scripting.executeScript({
    target: { tabId: tab.id, frameIds: [frameId || 0] },
    args: [onlySelection],
    func: selected => {
      const range = selected ? getSelection() : null;
      const nodes = [...document.querySelectorAll('a[href], area[href]')].filter(a => !range || range.containsNode(a, true)).map(a => a.href);
      if (range) nodes.push(...(range.toString().match(/https?:\/\/[^\s"'<>]+/g) || []));
      return [...new Set(nodes)].filter(u => /^(https?|ftp):/i.test(u) && u.split('#')[0] !== location.href.split('#')[0]).slice(0, 3000);
    },
  });
  if (!links?.length) { notify('Nenhum link encontrado.'); return; }
  const byOrigin = new Map();
  const items = [];
  for (const url of links) {
    // Os cookies são consultados por pasta do site: páginas grandes repetem o mesmo endereço base centenas de vezes.
    const base = url.split(/[?#]/)[0].replace(/[^/]*$/, '');
    if (!byOrigin.has(base)) byOrigin.set(base, await cookiesFor(url));
    items.push({ url, referrer: tab.url, userAgent: navigator.userAgent, cookies: byOrigin.get(base) });
  }
  try {
    const reply = await send({ type: 'batch', items });
    if (!reply?.ok) notify(reply?.error || 'O MDM não aceitou os links.');
  } catch { notify('Não consegui falar com o MDM. Verifique se o programa está instalado.'); }
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: 'link', title: 'Baixar link com o MDM', contexts: ['link'] });
    chrome.contextMenus.create({ id: 'media', title: 'Baixar com o MDM', contexts: ['image', 'video', 'audio'] });
    chrome.contextMenus.create({ id: 'selection', title: 'Baixar links selecionados com o MDM', contexts: ['selection'] });
    chrome.contextMenus.create({ id: 'page', title: 'Baixar todos os links com o MDM', contexts: ['page'] });
  });
  send({ type: 'ping' }).catch(() => {});
});
chrome.runtime.onStartup.addListener(() => { send({ type: 'ping' }).catch(() => {}); });

chrome.contextMenus.onClicked.addListener((info, tab) => {
  const referrer = info.frameUrl || info.pageUrl;
  if (info.menuItemId === 'link') isWeb(info.linkUrl) ? download({ url: info.linkUrl, referrer }) : notify('Este link não é de um arquivo.');
  else if (info.menuItemId === 'media') isWeb(info.srcUrl) ? download({ url: info.srcUrl, referrer }) : notify('Este vídeo é montado pela página. Use o botão "Baixar vídeo" sobre ele ou o ícone do MDM.');
  else batch(tab, info.frameId, info.menuItemId === 'selection');
});

// ---------- Pedidos do painel e da página ----------

const handlers = {
  async 'get-media'(_, sender) {
    const s = await settings();
    if (!s.enabled || !s.videoPanel || inSites(hostOf(sender.tab.url), [...NO_VIDEO, ...s.excludedSites])) return { show: false, items: [] };
    return { show: true, items: (await mediaOf(sender.tab.id)).items.filter(i => i.frameId === sender.frameId) };
  },
  'download-media': (m, sender) => download({ url: m.url, referrer: sender.url, size: m.size, variantUrl: m.variantUrl, fileName: mediaName(m.title || sender.tab.title, m.ext) }),
  async 'popup-state'(m) {
    let reply = null;
    try { reply = await send({ type: 'ping' }); } catch { /* programa não instalado */ }
    return { installed: !!reply, running: !!reply?.running, ...(await settings()), media: (await mediaOf(m.tabId)).items };
  },
  async 'popup-download'(m) {
    const tab = await chrome.tabs.get(m.tabId);
    return download({ url: m.item.url, referrer: tab.url, size: m.item.size, fileName: mediaName(tab.title, m.item.ext) });
  },
  'popup-batch': async m => batch(await chrome.tabs.get(m.tabId), 0, false),
  'popup-open': () => send({ type: 'show' }),
};

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  const handler = handlers[message?.type];
  // O painel só pode ser acionado por páginas da própria extensão.
  if (!handler || (message.type.startsWith('popup-') && !sender.url?.startsWith(chrome.runtime.getURL('')))) return;
  Promise.resolve(handler(message, sender)).then(respond, e => { console.warn('MDM:', e); respond(null); });
  return true;
});
