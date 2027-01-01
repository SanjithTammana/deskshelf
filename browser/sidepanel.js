import { applyThemeToDocument } from './shared/theme.js';

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.ds_theme_v1) applyThemeToDocument(changes.ds_theme_v1.newValue);
});

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1', 'ds_focus_state_v1']);
  applyThemeToDocument(res.ds_theme_v1);
  const focus = res.ds_focus_state_v1;
  const label = document.getElementById('episode-label');
  if (focus && Array.isArray(focus.blocklist) && focus.blocklist.length > 0) {
    label.textContent = `Focus Shield watching ${focus.blocklist.length} domain(s).`;
  } else {
    label.textContent = 'Active Workspace • Opt-in local capture ready.';
  }
})();

document.getElementById('btn-focus').addEventListener('click', () => {
  chrome.tabs.create({ url: chrome.runtime.getURL('focus.html') });
  document.getElementById('output').textContent = 'Opened Focus Shield.';
});

document.getElementById('btn-newtab').addEventListener('click', () => {
  chrome.tabs.create({ url: chrome.runtime.getURL('newtab.html') });
  document.getElementById('output').textContent = 'Opened DeskSpace New Tab.';
});

document.getElementById('btn-sync').addEventListener('click', () => {
  const out = document.getElementById('output');
  out.textContent = 'Syncing theme from desktop…';
  chrome.runtime.sendMessage({ type: 'DS_BRIDGE_SYNC' }, (resp) => {
    out.textContent = resp?.ok ? 'Theme synced from desktop.' : 'Desktop offline — kept local theme.';
  });
});

document.getElementById('btn-capture').addEventListener('click', () => {
  const out = document.getElementById('output');
  out.textContent = 'Requesting opt-in ISOLATED-world snapshot…';
  chrome.runtime.sendMessage({ type: 'DS_CAPTURE_ACTIVE_TAB' }, (resp) => {
    out.textContent = resp?.ok ? JSON.stringify(resp.snapshot, null, 2) : 'Skipped: ' + (resp?.error || 'unknown');
  });
});

document.getElementById('btn-wipe').addEventListener('click', () => {
  const out = document.getElementById('output');
  chrome.runtime.sendMessage({ type: 'DS_WIPE_LOCAL' }, (resp) => {
    out.textContent = resp?.ok ? 'Cleared local IA overrides & proposals cache.' : 'Cache clear failed.';
  });
});
