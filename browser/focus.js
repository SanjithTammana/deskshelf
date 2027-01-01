import { applyThemeToDocument, isSafeHttpUrl } from './shared/theme.js';

const FOCUS_KEY = 'ds_focus_state_v1';
const params = new URLSearchParams(location.search);
const rawDomain = params.get('domain') || '';
const rawTarget = params.get('target') || '';
const safeTarget = isSafeHttpUrl(rawTarget) ? rawTarget : '';
let blocklist = [];

if (rawDomain) {
  document.getElementById('rationale').textContent =
    `${rawDomain.slice(0, 64)} is paused during your Focus session. Take a brief breath before deciding.`;
}

function setStatus(msg) {
  document.getElementById('status').textContent = msg;
}

function renderBlocklist() {
  const ul = document.getElementById('blocklist-items');
  ul.replaceChildren();
  if (blocklist.length === 0) {
    const li = document.createElement('li');
    li.className = 'ds-muted';
    li.textContent = 'No paused domains configured yet.';
    ul.appendChild(li);
    return;
  }
  for (const domain of blocklist) {
    const li = document.createElement('li');
    li.className = 'block-item';
    const span = document.createElement('span');
    span.textContent = domain;
    const rm = document.createElement('button');
    rm.className = 'ds-btn';
    rm.type = 'button';
    rm.textContent = 'Remove';
    rm.addEventListener('click', () => {
      const next = blocklist.filter((d) => d !== domain);
      saveBlocklist(next, `Removed ${domain}`);
    });
    li.appendChild(span);
    li.appendChild(rm);
    ul.appendChild(li);
  }
}

function saveBlocklist(nextList, statusMsg) {
  chrome.runtime.sendMessage({ type: 'DS_FOCUS_SET_BLOCKLIST', blocklist: nextList }, (resp) => {
    if (resp?.ok) {
      blocklist = Array.isArray(resp.blocklist) ? resp.blocklist : nextList;
      renderBlocklist();
      setStatus(statusMsg);
    } else {
      setStatus('Could not update Focus blocklist.');
    }
  });
}

function pauseFor(minutes) {
  chrome.runtime.sendMessage({ type: 'DS_FOCUS_PAUSE', minutes }, (resp) => {
    if (!resp?.ok) {
      setStatus('Could not update Focus Shield.');
      return;
    }
    const when = new Date(resp.rebound_at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    document.getElementById('rebound-note').textContent = `Default rule untouched — auto-rebounds at ${when}.`;
    setStatus(`Paused for ${minutes}m.`);
    if (safeTarget) location.href = safeTarget;
  });
}

document.getElementById('btn-peek').addEventListener('click', () => pauseFor(2));
document.getElementById('btn-pause').addEventListener('click', () => pauseFor(25));
document.getElementById('btn-back').addEventListener('click', () => {
  location.href = chrome.runtime.getURL('newtab.html');
});
document.getElementById('btn-default').addEventListener('click', () => {
  const panel = document.getElementById('blocklist-panel');
  panel.hidden = !panel.hidden;
  chrome.runtime.sendMessage({ type: 'DS_OPEN_CONTROL' }, (resp) => {
    if (resp?.ok) setStatus('Opened DeskSpace Control & inline blocklist editor.');
    else setStatus(panel.hidden ? 'Blocklist editor closed.' : 'Editing local Focus blocklist (desktop offline).');
  });
});

document.getElementById('blocklist-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const input = document.getElementById('input-domain');
  const raw = String(input.value || '').trim().toLowerCase().replace(/^https?:\/\//, '').replace(/^www\./, '').replace(/\/.*$/, '');
  if (!/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/.test(raw)) {
    setStatus('Enter a valid domain (e.g. reddit.com).');
    return;
  }
  const next = Array.from(new Set([...blocklist, raw]));
  input.value = '';
  saveBlocklist(next, `Added ${raw} to Focus Shield.`);
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.ds_theme_v1) applyThemeToDocument(changes.ds_theme_v1.newValue);
});

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1', FOCUS_KEY]);
  applyThemeToDocument(res.ds_theme_v1);
  if (res[FOCUS_KEY] && Array.isArray(res[FOCUS_KEY].blocklist)) blocklist = res[FOCUS_KEY].blocklist;
  renderBlocklist();
})();
