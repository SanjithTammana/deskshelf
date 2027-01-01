import { sendBridgeMessage } from './shared/bridge.js';
import { isSafeHttpUrl, parseThemeExport } from './shared/theme.js';
import { IA_STORAGE_KEY, mergeIaRule } from './shared/ia.js';

const THEME_KEY = 'ds_theme_v1';
const FOCUS_KEY = 'ds_focus_state_v1';
const LAYOUT_KEY = 'ds_layout_v1';
const DNR_RULE_BASE = 1000;
const HOSTNAME_RE = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/;

let dnrQueue = Promise.resolve();
let iaQueue = Promise.resolve();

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
    const extFocus = chrome.runtime.getURL('focus.html');
    const seen = new Set();
    for (const rawDomain of focus.blocklist) {
      if (addRules.length >= 50) break;
      const clean = sanitizeDomain(rawDomain);
      if (!clean || seen.has(clean)) continue;
      seen.add(clean);
      addRules.push({
        id: DNR_RULE_BASE + addRules.length,
        priority: 1,
        action: {
          type: 'redirect',
          redirect: { url: extFocus + '?domain=' + encodeURIComponent(clean) }
        },
        condition: {
          requestDomains: [clean],
          resourceTypes: ['main_frame']
        }
      });
    }
  }
  await dnr.updateDynamicRules({ removeRuleIds: removeIds, addRules });
}

chrome.runtime.onInstalled.addListener(() => {
  if (chrome.sidePanel?.setPanelBehavior) {
    chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: true }).catch(() => {});
  }
});

chrome.alarms.onAlarm.addListener(async (alarm) => {
  if (alarm.name === 'ds_focus_rebound') {
    const res = await chrome.storage.local.get([FOCUS_KEY]);
    const focus = res[FOCUS_KEY] || { active: false };
    focus.rebound_at = 0;
    await chrome.storage.local.set({ [FOCUS_KEY]: focus });
    // storage.onChanged triggers serialized enqueueDnrSync automatically (F-C09).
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

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || typeof msg !== 'object') return false;

  if (msg.type === 'DS_BRIDGE_SYNC') {
    (async () => {
      const resp = await sendBridgeMessage({ type: 'theme_get', request_id: String(Date.now()) });
      if (resp.ok && resp.data?.payload) {
        const cleanTheme = parseThemeExport(resp.data.payload);
        await chrome.storage.local.set({ [THEME_KEY]: cleanTheme });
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
      const next = { ...cur, rebound_at: reboundAt }; // Default rule & blocklist untouched (Kovacs CHI '21)
      await chrome.storage.local.set({ [FOCUS_KEY]: next });
      await chrome.alarms.create('ds_focus_rebound', { when: reboundAt });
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

  if (msg.type === 'DS_WIPE_LOCAL') {
    (async () => {
      await chrome.storage.local.remove([IA_STORAGE_KEY, 'ds_recent_proposals_v1']);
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
        sendResponse({ ok: true, snapshot: result });
      } catch (e) {
        sendResponse({ ok: false, error: String(e?.message || e) });
      }
    })();
    return true;
  }

  return false;
});
