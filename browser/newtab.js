import { applyThemeToDocument, isSafeHttpUrl } from './shared/theme.js';
import { filterProposalsAgainstLayout } from './shared/ia.js';

const THEME_KEY = 'ds_theme_v1';
const LAYOUT_KEY = 'ds_layout_v1';

const DEFAULT_LAYOUT = {
  pageCount: 2,
  tiles: [
    { id: 't1', page: 0, title: 'GitHub', url: 'https://github.com' },
    { id: 't2', page: 0, title: 'Gmail', url: 'https://mail.google.com' },
    { id: 't3', page: 0, title: 'YouTube', url: 'https://www.youtube.com' },
    { id: 't4', page: 1, title: 'Docs', url: 'https://developer.mozilla.org' }
  ]
};

let currentPage = 0;
let layout = structuredClone(DEFAULT_LAYOUT);
let undoStack = [];
let wheelAccum = 0;
let wheelLockUntil = 0;

function renderLayout() {
  const pagesEl = document.getElementById('pages');
  const dotsEl = document.getElementById('dots');
  pagesEl.replaceChildren();
  dotsEl.replaceChildren();

  const pageCount = Math.max(1, layout.pageCount || 1);
  currentPage = Math.max(0, Math.min(pageCount - 1, currentPage));

  for (let p = 0; p < pageCount; p++) {
    const page = document.createElement('section');
    page.className = 'page';
    for (const tile of layout.tiles.filter((t) => (t.page || 0) === p)) {
      if (!isSafeHttpUrl(tile.url)) continue;
      const a = document.createElement('a');
      a.className = 'tile ds-card';
      a.href = tile.url;
      const label = document.createElement('span');
      label.className = 'tile-title';
      label.textContent = String(tile.title || tile.url).slice(0, 32); // textContent only (F-U03)
      a.appendChild(label);
      page.appendChild(a);
    }
    pagesEl.appendChild(page);

    const dot = document.createElement('button');
    dot.className = 'dot' + (p === currentPage ? ' active' : '');
    dot.type = 'button';
    dot.setAttribute('aria-label', 'Page ' + (p + 1));
    dot.addEventListener('click', () => goToPage(p));
    dotsEl.appendChild(dot);
  }
  pagesEl.style.transform = `translate3d(${-currentPage * 100}%, 0, 0)`;
  document.getElementById('btn-undo').hidden = undoStack.length === 0;
}

function goToPage(idx) {
  const pageCount = Math.max(1, layout.pageCount || 1);
  currentPage = Math.max(0, Math.min(pageCount - 1, idx));
  document.getElementById('pages').style.transform = `translate3d(${-currentPage * 100}%, 0, 0)`;
  Array.from(document.querySelectorAll('#dots .dot')).forEach((el, i) => {
    el.classList.toggle('active', i === currentPage);
  });
}

function renderProposals(rawProposals) {
  const strip = document.getElementById('proposal-strip');
  strip.replaceChildren();
  const { proposals } = filterProposalsAgainstLayout(layout, rawProposals);
  for (const prop of proposals) {
    const btn = document.createElement('button');
    btn.className = 'ds-btn';
    btn.type = 'button';
    btn.textContent = String(prop.label || 'Suggestion').slice(0, 40);
    btn.addEventListener('click', async () => {
      if (isSafeHttpUrl(prop.url)) {
        undoStack.push(structuredClone(layout));
        layout.tiles.push({ id: 't_' + Date.now(), page: currentPage, title: String(prop.label || 'Link').slice(0, 24), url: prop.url });
        await chrome.storage.local.set({ [LAYOUT_KEY]: layout });
        renderLayout();
      }
    });
    strip.appendChild(btn);
  }
}

// Smooth trackpad horizontal swipe with deadzone + cooldown hysteresis (PU.2).
window.addEventListener('wheel', (e) => {
  if (Math.abs(e.deltaX) <= Math.abs(e.deltaY)) return;
  const now = performance.now();
  if (now < wheelLockUntil) return;
  wheelAccum += e.deltaX;
  if (Math.abs(wheelAccum) >= 48) {
    goToPage(currentPage + (wheelAccum > 0 ? 1 : -1));
    wheelAccum = 0;
    wheelLockUntil = now + 280;
  }
}, { passive: true });

document.getElementById('btn-sync').addEventListener('click', () => {
  const status = document.getElementById('status');
  status.textContent = 'Syncing theme…';
  chrome.runtime.sendMessage({ type: 'DS_BRIDGE_SYNC' }, (resp) => {
    status.textContent = resp?.ok ? 'Theme synced from desktop.' : 'Desktop app offline — using local theme.';
  });
});

document.getElementById('btn-focus').addEventListener('click', () => {
  location.href = chrome.runtime.getURL('focus.html');
});

document.getElementById('btn-undo').addEventListener('click', async () => {
  if (undoStack.length === 0) return;
  layout = undoStack.pop();
  await chrome.storage.local.set({ [LAYOUT_KEY]: layout });
  renderLayout();
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local') return;
  if (changes[THEME_KEY]) applyThemeToDocument(changes[THEME_KEY].newValue);
  // Spatial invariance: storage echoes never rearrange existing tiles.
});

(async () => {
  const res = await chrome.storage.local.get([THEME_KEY, LAYOUT_KEY, 'ds_recent_proposals_v1']);
  applyThemeToDocument(res[THEME_KEY]);
  if (res[LAYOUT_KEY] && Array.isArray(res[LAYOUT_KEY].tiles)) layout = res[LAYOUT_KEY];
  renderLayout();
  renderProposals(res.ds_recent_proposals_v1 || []);
})();
