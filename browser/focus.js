import { applyThemeToDocument, isSafeHttpUrl } from './shared/theme.js';

const params = new URLSearchParams(location.search);
const rawDomain = params.get('domain') || '';
const rawTarget = params.get('target') || '';
const safeTarget = isSafeHttpUrl(rawTarget) ? rawTarget : '';

if (rawDomain) {
  document.getElementById('rationale').textContent =
    `${rawDomain.slice(0, 64)} is paused during your Focus session. Take a brief breath before deciding.`;
}

function pauseFor(minutes) {
  chrome.runtime.sendMessage({ type: 'DS_FOCUS_PAUSE', minutes }, (resp) => {
    if (!resp?.ok) {
      document.getElementById('status').textContent = 'Could not update Focus Shield.';
      return;
    }
    const when = new Date(resp.rebound_at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    document.getElementById('rebound-note').textContent = `Default rule untouched — auto-rebounds at ${when}.`;
    if (safeTarget) location.href = safeTarget;
  });
}

document.getElementById('btn-peek').addEventListener('click', () => pauseFor(2));
document.getElementById('btn-pause').addEventListener('click', () => pauseFor(25));
document.getElementById('btn-back').addEventListener('click', () => {
  location.href = chrome.runtime.getURL('newtab.html');
});
document.getElementById('btn-default').addEventListener('click', () => {
  document.getElementById('status').textContent = 'Edit permanent Focus defaults inside DeskSpace Control.';
});

(async () => {
  const res = await chrome.storage.local.get(['ds_theme_v1']);
  applyThemeToDocument(res.ds_theme_v1);
})();
