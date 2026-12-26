const $ = id => document.getElementById(id);
const ask = message => chrome.runtime.sendMessage(message);

(async () => {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  const { enabled } = await chrome.storage.local.get({ enabled: true });
  $('enabled').checked = enabled;
  $('enabled').addEventListener('change', e => chrome.storage.local.set({ enabled: e.target.checked }));
  $('batch').addEventListener('click', async () => { await ask({ type: 'popup-batch', tabId: tab.id }); window.close(); });
  $('open').addEventListener('click', async () => { await ask({ type: 'popup-open' }); window.close(); });
  $('batch').disabled = !/^https?:/.test(tab?.url || '');

  const s = await ask({ type: 'popup-state', tabId: tab.id });
  $('state').textContent = !s?.installed ? 'Programa não encontrado neste computador' : !s.capture ? 'Captura desligada nas opções do MDM' : s.running ? 'Conectado' : 'Pronto (o MDM abre sozinho quando precisar)';
  $('state').className = !s?.installed ? 'bad' : s.capture ? 'ok' : '';

  const media = (s?.media || []).reverse(); // o mais recente primeiro
  const clock = t => (t >= 3600 ? Math.floor(t / 3600) + ':' + String(Math.floor(t / 60) % 60).padStart(2, '0') : Math.floor(t / 60)) + ':' + String(Math.round(t) % 60).padStart(2, '0');
  $('none').hidden = media.length > 0;
  for (const item of media) {
    const li = document.createElement('li'), name = document.createElement('span'), get = document.createElement('button');
    const size = item.size > 0 ? ', ' + (item.size / 1048576).toLocaleString('pt-BR', { maximumFractionDigits: 1 }) + ' MB' : '';
    name.textContent = { hls: 'Vídeo' + (item.duration > 0 ? ' ' + clock(Math.round(item.duration)) : '') + (item.variants?.[0]?.height ? `, até ${Math.min(item.variants[0].width, item.variants[0].height)}p` : ''), audio: 'Áudio ' + item.ext.toUpperCase() + size, video: 'Vídeo ' + item.ext.toUpperCase() + size }[item.kind];
    name.title = item.url;
    get.textContent = 'Baixar';
    get.className = 'primary';
    get.addEventListener('click', async () => { get.disabled = true; get.textContent = await ask({ type: 'popup-download', tabId: tab.id, item }) ? 'Enviado' : 'Falhou'; });
    li.append(name, get);
    $('list').append(li);
  }
})();
