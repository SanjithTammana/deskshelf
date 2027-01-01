export const HOST_NAME = 'com.deskspace.host';
export const MAX_OUTBOUND_BYTES = 256 * 1024; // 256 KiB app-level cap (F-U06)
export const MAX_INBOUND_BYTES = 1024 * 1024; // Strict 1 MiB Chrome cap
const OFFLINE_COOLDOWN_MS = 30_000;
const COOLDOWN_KEY = 'ds_bridge_offline_until';
const IN_FLIGHT_MAP = new Map();

function byteLengthUtf8(str) {
  return new TextEncoder().encode(str).length;
}

const DEDUP_READ_TYPES = new Set(['hello', 'theme_get', 'board_get', 'ia_list', 'focus_get', 'status_get', 'sync_snapshot', 'threads_get']);
const BRIDGE_TIMEOUT_MS = 5_000;

/**
 * Lazy single-spine Native Messaging client (the ONLY file calling connectNative).
 * No timer-driven retries and no persistent idle port so the MV3 service worker sleeps cleanly (F-U02).
 * Single-flight dedup applies strictly to idempotent parameterless reads (Pass2-#11).
 */
export async function sendBridgeMessage(message, options = {}) {
  if (!message || typeof message !== 'object') {
    return { ok: false, error: 'invalid_message' };
  }
  const encoded = JSON.stringify(message);
  if (byteLengthUtf8(encoded) > MAX_OUTBOUND_BYTES) {
    return { ok: false, error: 'frame_too_large' };
  }

  const bypassCooldown = options && options.bypassCooldown === true;
  const msgType = String(message.type || '');
  if (bypassCooldown || !DEDUP_READ_TYPES.has(msgType)) {
    return sendBridgeMessageInner(message, bypassCooldown);
  }
  if (IN_FLIGHT_MAP.has(msgType)) return IN_FLIGHT_MAP.get(msgType);

  const p = sendBridgeMessageInner(message, false).finally(() => IN_FLIGHT_MAP.delete(msgType));
  IN_FLIGHT_MAP.set(msgType, p);
  return p;
}

async function sendBridgeMessageInner(message, bypassCooldown) {

  const runtime = globalThis.chrome && globalThis.chrome.runtime;
  if (!runtime || typeof runtime.connectNative !== 'function') {
    return { ok: false, error: 'native_messaging_unavailable' };
  }

  const session = globalThis.chrome && globalThis.chrome.storage && globalThis.chrome.storage.session;
  if (session && !bypassCooldown) {
    try {
      const state = await session.get([COOLDOWN_KEY]);
      const until = Number(state[COOLDOWN_KEY] || 0);
      if (Date.now() < until) return { ok: false, error: 'deskspace_offline_cooldown' };
    } catch {}
  }

  return new Promise((resolve) => {
    let settled = false;
    let port = null;
    let timeoutId = 0;
    const finish = async (result, markOffline = false) => {
      if (settled) return;
      settled = true;
      if (timeoutId) clearTimeout(timeoutId);
      try { if (port) port.disconnect(); } catch {}
      if (session) {
        try {
          if (markOffline) await session.set({ [COOLDOWN_KEY]: Date.now() + OFFLINE_COOLDOWN_MS });
          else if (result && result.ok) await session.remove([COOLDOWN_KEY]);
        } catch {}
      }
      resolve(result);
    };

    timeoutId = setTimeout(() => {
      finish({ ok: false, error: 'bridge_timeout' }, true);
    }, BRIDGE_TIMEOUT_MS);

    try {
      port = runtime.connectNative(HOST_NAME);
      port.onMessage.addListener((resp) => {
        const size = byteLengthUtf8(JSON.stringify(resp || {}));
        if (size > MAX_INBOUND_BYTES) {
          finish({ ok: false, error: 'inbound_too_large' });
          return;
        }
        if (resp && resp.ok === false) {
          finish({ ok: false, error: resp.error || 'bridge_error', data: resp }, resp.error === 'deskspace_offline');
          return;
        }
        finish({ ok: true, data: resp });
      });
      port.onDisconnect.addListener(() => {
        const msg = runtime.lastError ? runtime.lastError.message : 'disconnected';
        finish({ ok: false, error: msg }, true);
      });
      port.postMessage(message);
    } catch (e) {
      finish({ ok: false, error: String(e && e.message ? e.message : e) }, true);
    }
  });
}
