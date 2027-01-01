import { applyThemeToDocument, isSafeHttpUrl } from './shared/theme.js';
import { filterProposalsAgainstLayout } from './shared/ia.js';

const THEME_KEY = 'ds_theme_v1';
const LAYOUT_KEY = 'ds_layout_v1';

const PRESETS = [
  { schema_version: 1, name: 'Nothing', accent: '#D71921', surface: '#0B0B0C', text: '#F4F4F4', pattern: 'dots', glass_clearness: 0.34, recolor_icons: true },
  { schema_version: 1, name: 'Graphite', accent: '#D71921', surface: '#101012', text: '#F2F2F2', pattern: 'glow', glass_clearness: 0.38, recolor_icons: true },
  { schema_version: 1, name: 'Ivory & Gold', accent: '#6E5316', surface: '#FBF8F1', text: '#9C7A2A', pattern: 'glow', glass_clearness: 0.42, recolor_icons: true },
  { schema_version: 1, name: 'Obsidian & Gold', accent: '#F4DC9C', surface: '#0D0C09', text: '#DDB95E', pattern: 'glow', glass_clearness: 0.34, recolor_icons: true },
  { schema_version: 1, name: 'Paper', accent: '#D71921', surface: '#FFFFFF', text: '#141414', pattern: 'dots', glass_clearness: 0.38, recolor_icons: true },
  { schema_version: 1, name: 'Moss', accent: '#A7C785', surface: '#111912', text: '#E7EEDD', pattern: 'glow', glass_clearness: 0.38, recolor_icons: true }
];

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

function setStatus(msg) {
  document.getElementById('status').textContent = msg;
}

function renderThemeDrawer() {
  const drawer = document.getElementById('theme-drawer');
  drawer.replaceChildren();
  for (const preset of PRESETS) {
    const btn = document.createElement('button');
    btn.className = 'ds-btn';
    btn.type = 'button';
    btn.textContent = preset.name;
    btn.setAttribute('data-preset', preset.name);
    btn.addEventListener('click', async () => {
      applyThemeToDocument(preset);
      await chrome.storage.local.set({ [THEME_KEY]: preset });
      setStatus(`Applied theme: ${preset.name}`);
    });
    drawer.appendChild(btn);
  }
}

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
      label.textContent = String(tile.title || tile.url).slice(0, 32);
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
        setStatus(`Added tile: ${prop.label}`);
      }
    });
    strip.appendChild(btn);
  }
}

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

document.getElementById('btn-themes').addEventListener('click', () => {
  const drawer = document.getElementById('theme-drawer');
  drawer.hidden = !drawer.hidden;
  document.getElementById('add-tile-form').hidden = true;
  setStatus(drawer.hidden ? 'Theme picker closed.' : 'Select a DeskSpace theme preset.');
});

document.getElementById('btn-add-tile').addEventListener('click', () => {
  const form = document.getElementById('add-tile-form');
  form.hidden = !form.hidden;
  document.getElementById('theme-drawer').hidden = true;
  setStatus(form.hidden ? 'Add tile cancelled.' : 'Enter a title and https:// URL.');
});

document.getElementById('add-tile-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const titleEl = document.getElementById('input-tile-title');
  const urlEl = document.getElementById('input-tile-url');
  const rawTitle = String(titleEl.value || '').trim();
  const rawUrl = String(urlEl.value || '').trim();
  if (!isSafeHttpUrl(rawUrl)) {
    setStatus('Blocked unsafe URL — use http:// or https://');
    return;
  }
  const safeHref = new URL(rawUrl).href;
  const title = (rawTitle || new URL(safeHref).hostname).slice(0, 24);
  undoStack.push(structuredClone(layout));
  layout.tiles.push({ id: 'u_' + Date.now(), page: currentPage, title, url: safeHref });
  await chrome.storage.local.set({ [LAYOUT_KEY]: layout });
  titleEl.value = '';
  urlEl.value = '';
  document.getElementById('add-tile-form').hidden = true;
  renderLayout();
  setStatus(`Saved tile: ${title}`);
});

document.getElementById('btn-sync').addEventListener('click', () => {
  setStatus('Syncing theme…');
  chrome.runtime.sendMessage({ type: 'DS_BRIDGE_SYNC' }, (resp) => {
    setStatus(resp?.ok ? 'Theme synced from desktop.' : 'Desktop app offline — using local theme.');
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
  setStatus('Undid last layout change.');
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local') return;
  if (changes[THEME_KEY]) applyThemeToDocument(changes[THEME_KEY].newValue);
});

(async () => {
  renderThemeDrawer();
  const res = await chrome.storage.local.get([THEME_KEY, LAYOUT_KEY, 'ds_recent_proposals_v1']);
  applyThemeToDocument(res[THEME_KEY]);
  if (res[LAYOUT_KEY] && Array.isArray(res[LAYOUT_KEY].tiles)) layout = res[LAYOUT_KEY];
  renderLayout();
  renderProposals(res.ds_recent_proposals_v1 || []);
})();
