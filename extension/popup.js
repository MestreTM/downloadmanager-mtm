const $ = id => document.getElementById(id);
const ask = message => chrome.runtime.sendMessage(message);
const t = (key, ...values) => chrome.i18n.getMessage(key, values.map(String));

// O MDM se atualizou com o navegador aberto: os arquivos já são novos, mas a extensão carregada ainda é a antiga.
if (!t('download')) chrome.runtime.reload();
document.documentElement.lang = t('@@ui_locale').replace('_', '-');
for (const e of document.querySelectorAll('[data-text]')) e.textContent = t(e.dataset.text);

(async () => {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  const { enabled } = await chrome.storage.local.get({ enabled: true });
  $('enabled').checked = enabled;
  $('enabled').addEventListener('change', e => chrome.storage.local.set({ enabled: e.target.checked }));
  $('batch').addEventListener('click', async () => { await ask({ type: 'popup-batch', tabId: tab.id }); window.close(); });
  $('open').addEventListener('click', async () => { await ask({ type: 'popup-open' }); window.close(); });
  $('batch').disabled = !/^https?:/.test(tab?.url || '');

  const s = await ask({ type: 'popup-state', tabId: tab.id });
  $('state').textContent = t(!s?.installed ? 'notInstalled' : !s.capture ? 'captureOff' : s.running ? 'connected' : 'ready');
  $('state').className = !s?.installed ? 'bad' : s.capture ? 'ok' : '';

  const media = (s?.media || []).reverse(); // o mais recente primeiro
  const clock = s => (s >= 3600 ? Math.floor(s / 3600) + ':' + String(Math.floor(s / 60) % 60).padStart(2, '0') : Math.floor(s / 60)) + ':' + String(Math.round(s) % 60).padStart(2, '0');
  $('none').hidden = media.length > 0;
  for (const item of media) {
    const li = document.createElement('li'), name = document.createElement('span'), get = document.createElement('button');
    const size = item.size > 0 ? ', ' + (item.size / 1048576).toLocaleString(undefined, { maximumFractionDigits: 1 }) + ' MB' : '';
    name.textContent = { hls: t('video') + (item.duration > 0 ? ' ' + clock(Math.round(item.duration)) : '') + (item.variants?.[0]?.height ? ', ' + t('upTo', Math.min(item.variants[0].width, item.variants[0].height) + 'p') : ''), audio: t('audio') + ' ' + item.ext.toUpperCase() + size, video: t('video') + ' ' + item.ext.toUpperCase() + size }[item.kind];
    name.title = item.url;
    get.textContent = t('download');
    get.className = 'primary';
    get.addEventListener('click', async () => { get.disabled = true; get.textContent = t(await ask({ type: 'popup-download', tabId: tab.id, item }) ? 'sent' : 'failed'); });
    li.append(name, get);
    $('list').append(li);
  }
})();
