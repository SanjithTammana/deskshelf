export const IA_STORAGE_KEY = 'ds_ia_overrides_v1';
export const ALLOWED_PRIMITIVES = new Set(['partition', 'hierarchy', 'order', 'vocabulary']);

function ruleKey(primitive, targetKey) {
  return primitive + '::' + targetKey;
}

/**
 * Merges incoming remote IA override rule using monotonic rev + tombstone semantics
 * so offline deletes never resurrect on reconnect (F-U05).
 */
export function mergeIaRule(localMap, incoming) {
  const next = Object.create(null);
  if (localMap && typeof localMap === 'object') {
    for (const k of Object.keys(localMap)) next[k] = localMap[k];
  }
  if (!incoming || !ALLOWED_PRIMITIVES.has(incoming.primitive) || typeof incoming.target_key !== 'string') {
    return next;
  }
  const id = ruleKey(incoming.primitive, incoming.target_key);
  const existing = next[id];
  const inRev = Number(incoming.rev || 0);
  const exRev = existing ? Number(existing.rev || 0) : -1;
  if (inRev >= exRev) {
    next[id] = {
      primitive: incoming.primitive,
      target_key: incoming.target_key,
      value: incoming.value ?? null,
      rev: inRev,
      deleted: Boolean(incoming.deleted),
      updated_at: Number(incoming.updated_at || Date.now())
    };
  }
  return next;
}

export function activeIaRules(ruleMap) {
  if (!ruleMap || typeof ruleMap !== 'object') return [];
  const out = [];
  for (const k of Object.keys(ruleMap)) {
    const r = ruleMap[k];
    if (r && !r.deleted) out.push(r);
  }
  return out;
}

/**
 * Ensures background proposals NEVER mutate user layout L (PU.1).
 * Returns a fresh copy of layout unchanged alongside the proposal strip list.
 */
export function filterProposalsAgainstLayout(layout, proposals) {
  const frozenLayout = structuredClone(layout || { tiles: [], pageCount: 1 });
  const list = Array.isArray(proposals) ? proposals.slice(0, 3) : [];
  return { layout: frozenLayout, proposals: list };
}
