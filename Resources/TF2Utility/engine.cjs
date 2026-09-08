'use strict';

// Uses the same GC UseItem message as TF2Autobot's TF2GC queue. Only backpack
// expanders are exposed here; there is no general-purpose item mutation API.
const MAX_SLOTS = 4000;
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
module.exports = { snapshot, useExpander, MAX_SLOTS };
