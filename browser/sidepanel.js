import { applyThemeToDocument } from './shared/theme.js';

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1']);
  applyThemeToDocument(res.ds_theme_v1);
})();

document.getElementById('btn-focus').addEventListener('click', () => {
  chrome.tabs.create({ url: chrome.runtime.getURL('focus.html') });
});

document.getElementById('btn-capture').addEventListener('click', () => {
  const out = document.getElementById('output');
  out.textContent = 'Requesting opt-in ISOLATED-world snapshot…';
  chrome.runtime.sendMessage({ type: 'DS_CAPTURE_ACTIVE_TAB' }, (resp) => {
    out.textContent = resp?.ok ? JSON.stringify(resp.snapshot, null, 2) : 'Skipped: ' + (resp?.error || 'unknown');
  });
});
