'use strict';

// Uses the same GC UseItem message as TF2Autobot's TF2GC queue. Only backpack
// expanders are exposed here; there is no general-purpose item mutation API.
const MAX_SLOTS = 4000;
const SLOTS_PER_EXPANDER = 100;
// 50 slots (the smallest backpack) to 4,000 takes at most 40 expanders.
const MAX_BATCH = 40;
const idOf = item => String(item?.id ?? '');
const isExpander = item => Number(item?.def_index) === 5050 && /^[1-9][0-9]*$/.test(idOf(item));

function snapshot(tf2, steamID) {
  if (!Array.isArray(tf2.backpack) || !Number.isSafeInteger(tf2.backpackSlots) || tf2.backpackSlots < 50)
    throw new Error('BACKPACK_UNAVAILABLE');
  return {
    steamID, slots: tf2.backpackSlots, occupied: tf2.backpack.length,
    premium: Boolean(tf2.premium), expanders: tf2.backpack.filter(isExpander).map(idOf)
  };
}

function useExpander(tf2, request, { timeoutMs = 25000, pollMs = 100, onSent = () => {} } = {}) {
  return new Promise((resolve, reject) => {
    const before = snapshot(tf2, request.steamID);
    if (!tf2.haveGCSession) return reject(new Error('GC_DISCONNECTED'));
    if (!/^[1-9][0-9]*$/.test(request.assetID ?? '') || !before.expanders.includes(request.assetID))
      return reject(new Error('ITEM_UNAVAILABLE'));
    if (before.slots >= MAX_SLOTS) return reject(new Error('MAX_CAPACITY'));
    if (before.slots !== request.expectedSlots) return reject(new Error('BACKPACK_CHANGED'));
    let removed = false, timer, poll;
    const cleanup = () => { clearTimeout(timer); clearInterval(poll); tf2.off('itemRemoved', onRemoved); };
    const check = () => {
      if (removed && tf2.backpackSlots > before.slots) {
        cleanup(); resolve({ beforeSlots: before.slots, ...snapshot(tf2, request.steamID) });
      }
    };
    const onRemoved = item => { if (idOf(item) === request.assetID) { removed = true; check(); } };
    tf2.on('itemRemoved', onRemoved);
    timer = setTimeout(() => { cleanup(); reject(new Error('USE_UNCERTAIN')); }, timeoutMs);
    poll = setInterval(check, pollMs);
    try { onSent(); tf2.useItem(request.assetID); }
    catch { cleanup(); reject(new Error('USE_UNCERTAIN')); }
  });
}

const usableCount = slots => Math.max(0, Math.ceil((MAX_SLOTS - slots) / SLOTS_PER_EXPANDER));
const validBatch = ids => Array.isArray(ids) && ids.length >= 1 && ids.length <= MAX_BATCH &&
  ids.every(id => typeof id === 'string' && /^[1-9][0-9]*$/.test(id)) && new Set(ids).size === ids.length;

// Uses the listed expanders one at a time in one GC session. Every item is
// checked before the first is sent; each use must be confirmed before the next
// is sent, and the first problem stops the batch with no retry. A rejection
// carries `used` (confirmed uses) and `slots` (capacity after them).
async function useExpanders(tf2, request, { onSent = () => {}, onUsed = () => {}, ...options } = {}) {
  const before = snapshot(tf2, request.steamID);
  if (!tf2.haveGCSession) throw new Error('GC_DISCONNECTED');
  const ids = request.assetIDs;
  if (!validBatch(ids) || !ids.every(id => before.expanders.includes(id))) throw new Error('ITEM_UNAVAILABLE');
  if (before.slots >= MAX_SLOTS) throw new Error('MAX_CAPACITY');
  if (before.slots !== request.expectedSlots) throw new Error('BACKPACK_CHANGED');
  // Never consume an expander that could no longer add capacity.
  if (ids.length > usableCount(before.slots)) throw new Error('MAX_CAPACITY');
  let slots = before.slots, result;
  for (const [index, assetID] of ids.entries()) {
    try {
      result = await useExpander(tf2, { steamID: request.steamID, assetID, expectedSlots: slots },
                                 { ...options, onSent: () => onSent(index, ids.length) });
    } catch (error) { throw Object.assign(error, { used: index, slots }); }
    slots = result.slots;
    onUsed(index + 1, slots);
  }
  return { ...result, beforeSlots: before.slots, used: ids.length };
}
module.exports = { snapshot, useExpander, useExpanders, validBatch, MAX_SLOTS, MAX_BATCH };
