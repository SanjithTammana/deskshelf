import { applyThemeToDocument } from './shared/theme.js';

const FOCUS_KEY = 'ds_focus_state_v1';
const HOSTNAME_RE = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/;
const params = new URLSearchParams(location.search);
const rawDomain = String(params.get('domain') || '').trim().toLowerCase().replace(/^www\./, '');
const validDomain = HOSTNAME_RE.test(rawDomain) ? rawDomain : '';
const rawTarget = location.hash.startsWith('#target=') ? location.hash.slice(8) : '';
let blocklist = [];
let safeTarget = '';

function updateRationale() {
  const el = document.getElementById('rationale');
  if (!el) return;
  const inList = validDomain && blocklist.some((d) => String(d || '').toLowerCase().replace(/^www\./, '') === validDomain);
  el.textContent = inList
    ? `${validDomain.slice(0, 64)} is paused during your Focus session. Take a brief breath before deciding.`
    : 'Focus Shield is active. Take a brief breath before deciding where to go next.';
}

/** Strict same-domain safe return URL validator (P-RT-4, RT1-#2): blocks open redirects, userinfo, backslashes, non-http(s). */
export function resolveSafeReturnUrl(domain, candidateUrl, activeBlocklist) {
  if (!domain || !HOSTNAME_RE.test(domain)) return '';
  if (!Array.isArray(activeBlocklist)) return '';
  const inBlocklist = activeBlocklist.some((d) => String(d || '').toLowerCase().replace(/^www\./, '') === domain);
  if (!inBlocklist) return '';
  if (!candidateUrl || typeof candidateUrl !== 'string' || candidateUrl.includes('\\')) return '';
  let parsed;
  try { parsed = new URL(candidateUrl); } catch { return ''; }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return '';
  if (parsed.username || parsed.password) return '';
  const targetHost = parsed.hostname.toLowerCase().replace(/^www\./, '');
  if (targetHost !== domain && !targetHost.endsWith('.' + domain)) return '';
  return parsed.href;
}

updateRationale();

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
      // Deliberate 2-step confirmation friction so permanent rule removal takes intent (vs temporary Pause).
      if (rm.dataset.confirm !== '1') {
        rm.dataset.confirm = '1';
        rm.textContent = 'Confirm?';
        setTimeout(() => {
          if (rm.isConnected) { rm.dataset.confirm = ''; rm.textContent = 'Remove'; }
        }, 4000);
        return;
      }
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
      safeTarget = resolveSafeReturnUrl(validDomain, rawTarget, blocklist);
      updateRationale();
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
  if (panel.hidden) {
    setStatus('Blocklist editor closed.');
    return;
  }
  chrome.runtime.sendMessage({ type: 'DS_OPEN_CONTROL' }, (resp) => {
    if (chrome.runtime?.lastError || !resp?.ok) setStatus('Editing local Focus blocklist (desktop offline).');
    else setStatus('Opened DeskSpace Control & inline blocklist editor.');
  });
});

document.getElementById('blocklist-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const input = document.getElementById('input-domain');
  const raw = String(input.value || '').trim().toLowerCase().replace(/^https?:\/\//, '').replace(/^www\./, '').replace(/\/.*$/, '');
  if (!HOSTNAME_RE.test(raw)) {
    setStatus('Enter a valid domain (e.g. reddit.com).');
    return;
  }
  const next = Array.from(new Set([...blocklist, raw]));
  input.value = '';
  saveBlocklist(next, `Added ${raw} to Focus Shield.`);
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local') return;
  if (changes.ds_theme_v1) applyThemeToDocument(changes.ds_theme_v1.newValue);
  if (changes[FOCUS_KEY]) {
    const next = changes[FOCUS_KEY].newValue;
    blocklist = next && Array.isArray(next.blocklist) ? next.blocklist : [];
    safeTarget = resolveSafeReturnUrl(validDomain, rawTarget, blocklist);
    updateRationale();
    renderBlocklist();
  }
});

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1', FOCUS_KEY]);
  applyThemeToDocument(res.ds_theme_v1);
  if (res[FOCUS_KEY] && Array.isArray(res[FOCUS_KEY].blocklist)) blocklist = res[FOCUS_KEY].blocklist;
  safeTarget = resolveSafeReturnUrl(validDomain, rawTarget, blocklist);
  updateRationale();
  renderBlocklist();
})();
