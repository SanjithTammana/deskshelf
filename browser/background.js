import { sendBridgeMessage } from './shared/bridge.js';
import { isSafeHttpUrl, parseThemeExport } from './shared/theme.js';
import { IA_STORAGE_KEY, mergeIaRule } from './shared/ia.js';

const THEME_KEY = 'ds_theme_v1';
const FOCUS_KEY = 'ds_focus_state_v1';
const DB_INSTANCE_KEY = 'ds_db_instance_id_v1';
const PROPOSALS_KEY = 'ds_recent_proposals_v1';
const PAUSED_KEY = 'ds_bridge_paused_v1';
const DNR_RULE_BASE = 1000;
const HOSTNAME_RE = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/;

let dnrQueue = Promise.resolve();
let iaQueue = Promise.resolve();
let tabEventTimer = 0;
let cachedFocus = null;

function sanitizeDomain(raw) {
  let s = String(raw || '').trim().toLowerCase();
  if (!s) return null;
  if (s.includes('://')) {
    try { s = new URL(s).hostname.toLowerCase(); } catch { return null; }
  }
  s = s.replace(/^\*\./, '').replace(/^www\./, '').replace(/\/.*$/, '');
  return HOSTNAME_RE.test(s) ? s : null;
}

function enqueueDnrSync(focus) {
  cachedFocus = focus || null;
  dnrQueue = dnrQueue.then(() => syncFocusDnrRulesInner(focus)).catch((e) => {
    console.warn('DeskSpace DNR sync failed:', e?.message || e);
  });
  return dnrQueue;
}

async function syncFocusDnrRulesInner(focus) {
  const dnr = globalThis.chrome?.declarativeNetRequest;
  if (!dnr || typeof dnr.updateDynamicRules !== 'function') return;
  const existing = await dnr.getDynamicRules();
  const removeIds = existing.filter((r) => r.id >= DNR_RULE_BASE).map((r) => r.id);
  const addRules = [];
  const active = focus && focus.active && Date.now() >= (focus.rebound_at || 0);
  if (active && Array.isArray(focus.blocklist)) {
    const seen = new Set();
    for (const rawDomain of focus.blocklist) {
      if (addRules.length >= 50) break;
      const clean = sanitizeDomain(rawDomain);
      if (!clean || seen.has(clean)) continue;
      seen.add(clean);
      // Block network request at DNR layer (works with zero host_permissions & zero web_accessible_resources).
      // chrome.tabs.onUpdated below redirects the tab to focus.html with full #target= preservation.
      addRules.push({
        id: DNR_RULE_BASE + addRules.length,
        priority: 1,
        action: { type: 'block' },
        condition: {
          urlFilter: `||${clean}^`,
          resourceTypes: ['main_frame']
        }
      });
    }
  }
  await dnr.updateDynamicRules({ removeRuleIds: removeIds, addRules });
}

async function checkDbInstanceReset(remoteInstanceId) {
  if (!remoteInstanceId || typeof remoteInstanceId !== 'string') return;
  const res = await chrome.storage.local.get([DB_INSTANCE_KEY]);
  const prev = res[DB_INSTANCE_KEY];
  if (prev && prev !== remoteInstanceId) {
    // Desktop DB was wiped — clear IA rules, proposals & Focus cache so stale revs cannot resurrect (RT1-#1, Dogfood-#5).
    await chrome.storage.local.remove([IA_STORAGE_KEY, PROPOSALS_KEY, FOCUS_KEY]);
    await enqueueDnrSync(null);
  }
  if (prev !== remoteInstanceId) {
    await chrome.storage.local.set({ [DB_INSTANCE_KEY]: remoteInstanceId });
  }
}

async function performFullSync({ bypassCooldown = false } = {}) {
  // Single bundled RPC (1 DeskSpaceHost.exe spawn instead of 2).
  const resp = await sendBridgeMessage(
    { type: 'sync_snapshot', protocol_version: 1, request_id: 'ss_' + Date.now() },
    { bypassCooldown }
  );
  if (resp.ok && resp.data?.payload) {
    const p = resp.data.payload;
    await chrome.storage.local.set({ [PAUSED_KEY]: Boolean(p.paused) });
    if (p.db_instance_id) await checkDbInstanceReset(p.db_instance_id);
    if (p.theme) {
      const cleanTheme = parseThemeExport(p.theme);
      await chrome.storage.local.set({ [THEME_KEY]: cleanTheme });
    }
    if (p.focus && Array.isArray(p.focus.rules) && p.focus.rules.length > 0) {
      const cur = (await chrome.storage.local.get([FOCUS_KEY]))[FOCUS_KEY];
      if (!cur || !Array.isArray(cur.blocklist) || cur.blocklist.length === 0) {
        const cleanList = Array.from(new Set(p.focus.rules.map((r) => sanitizeDomain(r.domain)).filter(Boolean))).slice(0, 50);
        if (cleanList.length > 0) {
          const reboundAt = (Number(p.focus.rebound_at) || 0) * 1000;
          const nextFocus = { active: true, rebound_at: reboundAt, blocklist: cleanList };
          await chrome.storage.local.set({ [FOCUS_KEY]: nextFocus });
          if (reboundAt > Date.now() && chrome.alarms?.create) {
            await chrome.alarms.create('ds_focus_rebound', { when: reboundAt });
          }
        }
      }
    }
    if (Array.isArray(p.ia_rules) && p.ia_rules.length > 0) {
      const res = await chrome.storage.local.get([IA_STORAGE_KEY]);
      let merged = res[IA_STORAGE_KEY];
      for (const rule of p.ia_rules) {
        merged = mergeIaRule(merged, rule);
      }
      await chrome.storage.local.set({ [IA_STORAGE_KEY]: merged });
    }
  }
  return resp;
}

async function restoreFocusDnrOnWake() {
  const res = await chrome.storage.local.get([FOCUS_KEY]);
  const focus = res[FOCUS_KEY] || null;
  if (focus && focus.rebound_at && Date.now() >= focus.rebound_at) {
    focus.rebound_at = 0;
    await chrome.storage.local.set({ [FOCUS_KEY]: focus });
  }
  await enqueueDnrSync(focus);
}

chrome.runtime.onInstalled.addListener(() => {
  if (chrome.sidePanel?.setPanelBehavior) {
    chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: true }).catch(() => {});
  }
  restoreFocusDnrOnWake().catch(() => {});
});

if (chrome.runtime.onStartup) {
  chrome.runtime.onStartup.addListener(() => {
    restoreFocusDnrOnWake().catch(() => {});
    performFullSync().catch(() => {});
  });
}

chrome.alarms.onAlarm.addListener(async (alarm) => {
  if (alarm.name === 'ds_focus_rebound') {
    const res = await chrome.storage.local.get([FOCUS_KEY]);
    const focus = res[FOCUS_KEY] || { active: false };
    focus.rebound_at = 0;
    await chrome.storage.local.set({ [FOCUS_KEY]: focus });
  }
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes[FOCUS_KEY]) {
    enqueueDnrSync(changes[FOCUS_KEY].newValue || null);
  }
});

chrome.omnibox.onInputEntered.addListener((text) => {
  const q = String(text || '').trim().toLowerCase();
  if (q === 'focus') {
    chrome.tabs.create({ url: chrome.runtime.getURL('focus.html') });
    return;
  }
  chrome.tabs.create({ url: chrome.runtime.getURL('newtab.html') });
});

// Redirect blocked main-frame navigations to focus.html with zero web_accessible_resources / zero host_permissions.
if (chrome.tabs?.onUpdated) {
  chrome.tabs.onUpdated.addListener(async (tabId, changeInfo) => {
    const navUrl = changeInfo.url || '';
    if (!navUrl || !isSafeHttpUrl(navUrl)) return;
    let focus = cachedFocus;
    if (!focus) {
      const res = await chrome.storage.local.get([FOCUS_KEY]);
      focus = res[FOCUS_KEY] || null;
      cachedFocus = focus;
    }
    if (!focus || !focus.active || Date.now() < (focus.rebound_at || 0) || !Array.isArray(focus.blocklist)) return;
    let host;
    try { host = new URL(navUrl).hostname.toLowerCase().replace(/^www\./, ''); } catch { return; }
    for (const rawDomain of focus.blocklist) {
      const clean = sanitizeDomain(rawDomain);
      if (clean && (host === clean || host.endsWith('.' + clean))) {
        const dest = `${chrome.runtime.getURL('focus.html')}?domain=${encodeURIComponent(clean)}#target=${navUrl}`;
        chrome.tabs.update(tabId, { url: dest }).catch(() => {});
        return;
      }
    }
  });
}

// Lightweight metadata-only tab telemetry (debounced, zero polling, sleeps cleanly).
if (chrome.tabs?.onActivated) {
  chrome.tabs.onActivated.addListener(({ tabId }) => {
    clearTimeout(tabEventTimer);
    tabEventTimer = setTimeout(async () => {
      try {
        const pausedState = await chrome.storage.local.get([PAUSED_KEY]);
        if (pausedState[PAUSED_KEY] === true) return;
        const tab = await chrome.tabs.get(tabId);
        if (!tab?.url || !isSafeHttpUrl(tab.url)) return;
        const domain = sanitizeDomain(tab.url) || '';
        await sendBridgeMessage({
          type: 'tab_event',
          request_id: 'te_' + Date.now(),
          payload: { url: tab.url, title: String(tab.title || '').slice(0, 120), domain, action: 'activated' }
        });
      } catch {}
    }, 800);
  });
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || typeof msg !== 'object') return false;

  if (msg.type === 'DS_BRIDGE_SYNC') {
    performFullSync({ bypassCooldown: msg.manual === true })
      .then((resp) => sendResponse(resp))
      .catch((e) => sendResponse({ ok: false, error: String(e?.message || e) }));
    return true;
  }

  if (msg.type === 'DS_PROPOSALS_GET') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'proposals_get',
        request_id: 'pg_' + Date.now(),
        payload: { query: String(msg.query || '').slice(0, 128) }
      });
      if (resp.ok && Array.isArray(resp.data?.payload)) {
        await chrome.storage.local.set({ [PROPOSALS_KEY]: resp.data.payload });
      }
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_EVICT_RANK') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'evict_rank',
        request_id: 'er_' + Date.now(),
        payload: { tabs: Array.isArray(msg.tabs) ? msg.tabs : [] }
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_THREADS_GET') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'threads_get',
        request_id: 'th_' + Date.now()
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_FOCUS_EVAL') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'focus_eval',
        request_id: 'fe_' + Date.now(),
        payload: { url: String(msg.url || ''), prior_visits: Math.max(0, Number(msg.prior_visits) || 0) }
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_TAB_EVENT') {
    (async () => {
      const p = msg.payload && typeof msg.payload === 'object' ? msg.payload : {};
      const resp = await sendBridgeMessage({
        type: 'tab_event',
        request_id: 'te_' + Date.now(),
        payload: p
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_IA_SET') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'ia_set',
        request_id: 'ias_' + Date.now(),
        payload: msg.payload || {}
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_IA_DELETE') {
    (async () => {
      const resp = await sendBridgeMessage({
        type: 'ia_delete',
        request_id: 'iad_' + Date.now(),
        payload: msg.payload || {}
      });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_WIPE_DESKTOP') {
    (async () => {
      const resp = await sendBridgeMessage({ type: 'wipe', request_id: 'wp_' + Date.now() });
      if (resp.ok) {
        await chrome.storage.local.remove([IA_STORAGE_KEY, PROPOSALS_KEY, FOCUS_KEY]);
        await enqueueDnrSync(null);
      }
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_OPEN_CONTROL') {
    (async () => {
      const resp = await sendBridgeMessage({ type: 'open_control', request_id: String(Date.now()) });
      sendResponse(resp);
    })();
    return true;
  }

  if (msg.type === 'DS_FOCUS_SET_BLOCKLIST') {
    (async () => {
      const cleanList = Array.isArray(msg.blocklist)
        ? Array.from(new Set(msg.blocklist.map(sanitizeDomain).filter(Boolean))).slice(0, 50)
        : [];
      const res = await chrome.storage.local.get([FOCUS_KEY]);
      const cur = res[FOCUS_KEY] || { active: true, rebound_at: 0 };
      const next = { ...cur, active: true, blocklist: cleanList };
      await chrome.storage.local.set({ [FOCUS_KEY]: next });
      sendBridgeMessage({ type: 'focus_set', request_id: 'fs_' + Date.now(), payload: { blocklist: cleanList } }).catch(() => {});
      sendResponse({ ok: true, blocklist: cleanList });
    })();
    return true;
  }

  if (msg.type === 'DS_FOCUS_PAUSE') {
    const minutes = Math.max(2, Math.min(120, Number(msg.minutes) || 25));
    (async () => {
      const res = await chrome.storage.local.get([FOCUS_KEY]);
      const cur = res[FOCUS_KEY] || { active: true, blocklist: [] };
      const reboundAt = Date.now() + minutes * 60_000;
      const next = { ...cur, rebound_at: reboundAt };
      await chrome.storage.local.set({ [FOCUS_KEY]: next });
      await chrome.alarms.create('ds_focus_rebound', { when: reboundAt });
      sendBridgeMessage({ type: 'focus_pause', request_id: 'fp_' + Date.now(), payload: { minutes } }).catch(() => {});
      sendResponse({ ok: true, rebound_at: reboundAt });
    })();
    return true;
  }

  if (msg.type === 'DS_MERGE_IA_RULE' && msg.rule) {
    iaQueue = iaQueue.then(async () => {
      const res = await chrome.storage.local.get([IA_STORAGE_KEY]);
      const merged = mergeIaRule(res[IA_STORAGE_KEY], msg.rule);
      await chrome.storage.local.set({ [IA_STORAGE_KEY]: merged });
      sendResponse({ ok: true });
    }).catch((e) => {
      sendResponse({ ok: false, error: String(e?.message || e) });
    });
    return true;
  }

  if (msg.type === 'DS_PROPOSAL_FEEDBACK') {
    const query = String(msg.query || '').slice(0, 128);
    const url = String(msg.url || '');
    const accepted = msg.accepted === true;
    (async () => {
      if (isSafeHttpUrl(url)) {
        const res = await chrome.storage.local.get([PROPOSALS_KEY]);
        if (Array.isArray(res[PROPOSALS_KEY])) {
          const next = res[PROPOSALS_KEY].filter((p) => p && p.url !== url);
          await chrome.storage.local.set({ [PROPOSALS_KEY]: next });
        }
        sendBridgeMessage({
          type: 'proposal_feedback',
          request_id: 'pfb_' + Date.now(),
          payload: { query, url, accepted }
        }).catch(() => {});
      }
      sendResponse({ ok: true });
    })();
    return true;
  }

  if (msg.type === 'DS_WIPE_LOCAL') {
    (async () => {
      await chrome.storage.local.remove([IA_STORAGE_KEY, PROPOSALS_KEY]);
      sendResponse({ ok: true });
    })();
    return true;
  }

  if (msg.type === 'DS_CAPTURE_ACTIVE_TAB') {
    (async () => {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      if (!tab || !tab.id || !isSafeHttpUrl(tab.url || '')) {
        sendResponse({ ok: false, error: 'unsupported_tab' });
        return;
      }
      if (!chrome.scripting?.executeScript) {
        sendResponse({ ok: false, error: 'scripting_permission_not_granted' });
        return;
      }
      try {
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          world: 'ISOLATED',
          files: ['extractor.js']
        });
        if (result && !result.bailout) {
          sendBridgeMessage({
            type: 'snapshot_ingest',
            request_id: 'sn_' + Date.now(),
            payload: { url: tab.url, title: tab.title || '', anchors: result.anchors, excerpt: result.excerpt, keywords: result.keywords }
          }).catch(() => {});
        }
        sendResponse({ ok: true, snapshot: result });
      } catch (e) {
        sendResponse({ ok: false, error: String(e?.message || e) });
      }
    })();
    return true;
  }

  return false;
});
