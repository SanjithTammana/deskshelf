export const HOST_NAME = 'com.deskspace.host';
export const MAX_OUTBOUND_BYTES = 256 * 1024; // 256 KiB app-level cap (F-U06)
export const MAX_INBOUND_BYTES = 1024 * 1024; // Strict 1 MiB Chrome cap
const OFFLINE_COOLDOWN_MS = 30_000;
const COOLDOWN_KEY = 'ds_bridge_offline_until';

function byteLengthUtf8(str) {
  return new TextEncoder().encode(str).length;
}

/**
 * Lazy single-spine Native Messaging client (the ONLY file calling connectNative).
 * No timer-driven retries and no persistent idle port so the MV3 service worker sleeps cleanly (F-U02).
 */
export async function sendBridgeMessage(message) {
  if (!message || typeof message !== 'object') {
    return { ok: false, error: 'invalid_message' };
  }
  const encoded = JSON.stringify(message);
  if (byteLengthUtf8(encoded) > MAX_OUTBOUND_BYTES) {
    return { ok: false, error: 'frame_too_large' };
  }

  const runtime = globalThis.chrome && globalThis.chrome.runtime;
  if (!runtime || typeof runtime.connectNative !== 'function') {
    return { ok: false, error: 'native_messaging_unavailable' };
  }

  const session = globalThis.chrome && globalThis.chrome.storage && globalThis.chrome.storage.session;
  if (session) {
    try {
      const state = await session.get([COOLDOWN_KEY]);
      const until = Number(state[COOLDOWN_KEY] || 0);
      if (Date.now() < until) return { ok: false, error: 'deskspace_offline_cooldown' };
    } catch {}
  }

  return new Promise((resolve) => {
    let settled = false;
    let port = null;
    const finish = async (result, markOffline = false) => {
      if (settled) return;
      settled = true;
      try { if (port) port.disconnect(); } catch {}
      if (markOffline && session) {
        try { await session.set({ [COOLDOWN_KEY]: Date.now() + OFFLINE_COOLDOWN_MS }); } catch {}
      }
      resolve(result);
    };

    try {
      port = runtime.connectNative(HOST_NAME);
      port.onMessage.addListener((resp) => {
        const size = byteLengthUtf8(JSON.stringify(resp || {}));
        if (size > MAX_INBOUND_BYTES) {
          finish({ ok: false, error: 'inbound_too_large' });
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
