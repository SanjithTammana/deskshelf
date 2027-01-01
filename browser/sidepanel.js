import { applyThemeToDocument } from './shared/theme.js';

function updateEpisodeLabel(focus, threads) {
  const label = document.getElementById('episode-label');
  if (!label) return;
  const parts = [];
  if (Array.isArray(threads) && threads.length > 0) {
    const names = threads.slice(0, 3).map((t) => String(t.label || 'project')).join(' · ');
    parts.push(`${threads.length} parallel thread(s): ${names}`);
  }
  if (focus && Array.isArray(focus.blocklist) && focus.blocklist.length > 0) {
    parts.push(`Focus Shield watching ${focus.blocklist.length} domain(s)`);
  }
  label.textContent = parts.length > 0 ? parts.join(' • ') + '.' : 'Active Workspace • Opt-in local capture ready.';
}

let lastFocusState = null;
let lastThreads = [];

function refreshThreads() {
  chrome.runtime.sendMessage({ type: 'DS_THREADS_GET' }, (resp) => {
    if (chrome.runtime?.lastError) return;
    if (resp?.ok && Array.isArray(resp.data?.payload)) {
      lastThreads = resp.data.payload;
      updateEpisodeLabel(lastFocusState, lastThreads);
    }
  });
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local') return;
  if (changes.ds_theme_v1) applyThemeToDocument(changes.ds_theme_v1.newValue);
  if (changes.ds_focus_state_v1) {
    lastFocusState = changes.ds_focus_state_v1.newValue || null;
    updateEpisodeLabel(lastFocusState, lastThreads);
  }
});

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1', 'ds_focus_state_v1']);
  applyThemeToDocument(res.ds_theme_v1);
  lastFocusState = res.ds_focus_state_v1 || null;
  updateEpisodeLabel(lastFocusState, lastThreads);
  refreshThreads();
})();

document.getElementById('btn-focus').addEventListener('click', () => {
  chrome.tabs.create({ url: chrome.runtime.getURL('focus.html') });
  document.getElementById('output').textContent = 'Opened Focus Shield.';
});

document.getElementById('btn-control').addEventListener('click', () => {
  const out = document.getElementById('output');
  chrome.runtime.sendMessage({ type: 'DS_OPEN_CONTROL' }, (resp) => {
    out.textContent = (!chrome.runtime?.lastError && resp?.ok) ? 'Opened DeskSpace Control.' : 'Desktop offline — start DeskSpace first.';
  });
});

document.getElementById('btn-newtab').addEventListener('click', () => {
  chrome.tabs.create({ url: chrome.runtime.getURL('newtab.html') });
  document.getElementById('output').textContent = 'Opened DeskSpace New Tab.';
});

document.getElementById('btn-sync').addEventListener('click', () => {
  const out = document.getElementById('output');
  out.textContent = 'Syncing theme from desktop…';
  chrome.runtime.sendMessage({ type: 'DS_BRIDGE_SYNC', manual: true }, (resp) => {
    out.textContent = resp?.ok ? 'Theme synced from desktop.' : 'Desktop offline — kept local theme.';
  });
});

function scrubPreviewText(raw) {
  return String(raw || '')
    .replace(/-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----/g, '[PEM_KEY]')
    .replace(/\b(?:AKIA|ASIA)[0-9A-Z]{16}\b/g, '[AWS_KEY_ID]')
    .replace(/\b(?:gh[pousr]_[0-9A-Za-z]{12,40}|github_pat_[0-9A-Za-z_]{20,90}|glpat-[0-9A-Za-z_-]{20,64}|hf_[0-9A-Za-z]{20,64})\b/g, '[TOKEN]')
    .replace(/\b(?:sk-ant-(?:api03|admin01|oat0[12])-[A-Za-z0-9_-]{20,}|sk-(?:proj|svcacct|admin)-[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{20,})\b/g, '[API_KEY]')
    .replace(/\b(?:sk|rk)_(?:live|prod|test)_[0-9A-Za-z]{10,99}\b/g, '[STRIPE_KEY]')
    .replace(/\b(?:xox[baprs]-[0-9A-Za-z-]{10,}|xapp-[A-Z0-9]-[0-9A-Za-z_-]{20,})\b/g, '[SLACK_TOKEN]')
    .replace(/\bAIza[0-9A-Za-z_-]{35}\b/g, '[GOOGLE_API_KEY]')
    .replace(/\b(?:Bearer|Basic)\s+[A-Za-z0-9_\-.+/=]{16,}/gi, '[AUTH_HEADER]')
    .replace(/\bey[A-Za-z0-9_-]{12,}\.ey[A-Za-z0-9/_-]{12,}\.[A-Za-z0-9/_-]{8,}\b/g, '[JWT]')
    .replace(/([?&](?:token|access_token|api_key|apikey|secret|sig|signature|auth|password|code)=)[^&#\s]+/gi, '$1[REDACTED]')
    .replace(/\b\d{3}-\d{2}-\d{4}\b/g, '[SSN]')
    .replace(/[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g, '[EMAIL]');
}

document.getElementById('btn-capture').addEventListener('click', () => {
  const out = document.getElementById('output');
  out.textContent = 'Requesting opt-in ISOLATED-world snapshot…';
  chrome.runtime.sendMessage({ type: 'DS_CAPTURE_ACTIVE_TAB' }, (resp) => {
    out.textContent = resp?.ok ? scrubPreviewText(JSON.stringify(resp.snapshot, null, 2)) : 'Skipped: ' + (resp?.error || 'unknown');
  });
});

document.getElementById('btn-wipe').addEventListener('click', () => {
  const out = document.getElementById('output');
  chrome.runtime.sendMessage({ type: 'DS_WIPE_LOCAL' }, (resp) => {
    out.textContent = resp?.ok ? 'Cleared local IA overrides & proposals cache.' : 'Cache clear failed.';
  });
});
