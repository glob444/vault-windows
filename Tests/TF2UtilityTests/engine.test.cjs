'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { snapshot, useExpander, useExpanders } = require('../../Resources/TF2Utility/engine.cjs');
const steamID = '76561198000000000';
function backpack() {
  return Object.assign(new EventEmitter(), {
    haveGCSession: true, backpackSlots: 300, premium: true,
    backpack: [{ id: '123', def_index: 5050 }, { id: '456', def_index: 5021 }],
    calls: [], useItem(id) { this.calls.push(id); }
  });
}
const request = { steamID, assetID: '123', expectedSlots: 300 };
test('snapshot reports GC capacity and only actual expander IDs', () => {
  assert.deepEqual(snapshot(backpack(), steamID), { steamID, slots: 300, occupied: 2, premium: true, expanders: ['123'] });
});
test('use requires both the exact removal and a reported capacity increase', async () => {
  const tf2 = backpack();
  let done = false;
  const pending = useExpander(tf2, request, { timeoutMs: 300, pollMs: 2 }).then(result => { done = true; return result; });
  tf2.emit('itemRemoved', { id: '456' });
  tf2.backpackSlots = 400;
  await new Promise(resolve => setTimeout(resolve, 15));
  assert.equal(done, false);
  tf2.backpack = [{ id: '456', def_index: 5021 }];
  tf2.emit('itemRemoved', { id: '123' });
  const result = await pending;
  assert.equal(result.slots, 400);
  assert.equal(result.beforeSlots, 300);
  assert.deepEqual(tf2.calls, ['123']);
  assert.equal(tf2.listenerCount('itemRemoved'), 0);
});
test('removal alone cannot be reported as a successful expansion; no retry occurs', async () => {
  const tf2 = backpack();
  const pending = useExpander(tf2, request, { timeoutMs: 20, pollMs: 2 });
  tf2.emit('itemRemoved', { id: '123' });
  await assert.rejects(pending, /USE_UNCERTAIN/);
  assert.deepEqual(tf2.calls, ['123']);
  assert.equal(tf2.listenerCount('itemRemoved'), 0);
});
test('missing, wrong-type, stale, disconnected, and full backpacks never send useItem', async () => {
  for (const [change, override, error] of [
    [() => {}, { assetID: '999' }, 'ITEM_UNAVAILABLE'],
    [() => {}, { assetID: '456' }, 'ITEM_UNAVAILABLE'],
    [() => {}, { expectedSlots: 400 }, 'BACKPACK_CHANGED'],
    [tf2 => { tf2.haveGCSession = false; }, {}, 'GC_DISCONNECTED'],
    [tf2 => { tf2.backpackSlots = 4000; }, { expectedSlots: 4000 }, 'MAX_CAPACITY'],
    [tf2 => { tf2.backpackSlots = undefined; }, {}, 'BACKPACK_UNAVAILABLE']
  ]) {
    const tf2 = backpack(); change(tf2);
    await assert.rejects(useExpander(tf2, { ...request, ...override }), new RegExp(error));
    assert.deepEqual(tf2.calls, []);
  }
});
test('capacity update after item removal is observed', async () => {
  const tf2 = backpack();
  const pending = useExpander(tf2, request, { timeoutMs: 300, pollMs: 2 });
  tf2.emit('itemRemoved', { id: '123' });
  setTimeout(() => { tf2.backpackSlots = 400; }, 10);
  assert.equal((await pending).slots, 400);
});

function stocked(ids, { slots = 300, failOn } = {}) {
  const tf2 = backpack();
  tf2.backpackSlots = slots;
  tf2.backpack = [...ids.map(id => ({ id, def_index: 5050 })), { id: '456', def_index: 5021 }];
  // Records the capacity Steam reported when each use was sent.
  tf2.useItem = function (id) {
    this.calls.push([id, this.backpackSlots]);
    if (id === failOn) throw new Error('send failed');
    setTimeout(() => { this.backpack = this.backpack.filter(item => item.id !== id); this.backpackSlots += 100; this.emit('itemRemoved', { id }); }, 2);
  };
  return tf2;
}
const batch = (assetIDs, expectedSlots = 300) => ({ steamID, assetIDs, expectedSlots });

test('a batch waits for each confirmation before sending the next expander', async () => {
  const tf2 = stocked(['123', '124', '125']), sent = [], used = [];
  const result = await useExpanders(tf2, batch(['123', '124', '125']), {
    pollMs: 2, onSent: (index, total) => sent.push(`${index}/${total}`), onUsed: (count, slots) => used.push([count, slots])
  });
  assert.deepEqual(tf2.calls, [['123', 300], ['124', 400], ['125', 500]]);
  assert.deepEqual(sent, ['0/3', '1/3', '2/3']);
  assert.deepEqual(used, [[1, 400], [2, 500], [3, 600]]);
  assert.equal(result.used, 3); assert.equal(result.slots, 600); assert.equal(result.beforeSlots, 300);
  assert.deepEqual(result.expanders, []);
  assert.equal(tf2.listenerCount('itemRemoved'), 0);
});

test('a batch stops at the first problem and reports what was confirmed', async () => {
  const failing = stocked(['123', '124', '125'], { failOn: '124' });
  await assert.rejects(useExpanders(failing, batch(['123', '124', '125']), { pollMs: 2 }),
    error => error.message === 'USE_UNCERTAIN' && error.used === 1 && error.slots === 400);
  assert.deepEqual(failing.calls.map(([id]) => id), ['123', '124']);
  const silent = stocked(['123', '124']);
  silent.useItem = function (id) { this.calls.push(id); };
  await assert.rejects(useExpanders(silent, batch(['123', '124']), { pollMs: 2, timeoutMs: 20 }),
    error => error.message === 'USE_UNCERTAIN' && error.used === 0 && error.slots === 300);
  assert.deepEqual(silent.calls, ['123']);
  assert.equal(silent.listenerCount('itemRemoved'), 0);
});

test('invalid, stale, and over-capacity batches never send useItem', async () => {
  const many = Array.from({ length: 41 }, (_, index) => String(index + 1));
  for (const [ids, request, error] of [
    [['123'], batch(['123', '123']), 'ITEM_UNAVAILABLE'],
    [['123'], batch(['123', '999']), 'ITEM_UNAVAILABLE'],
    [['123'], batch(['123', '456']), 'ITEM_UNAVAILABLE'],
    [['123'], batch('123'), 'ITEM_UNAVAILABLE'],
    [['123'], batch([]), 'ITEM_UNAVAILABLE'],
    [many, batch(many), 'ITEM_UNAVAILABLE'],
    [['123'], batch(['123'], 400), 'BACKPACK_CHANGED'],
    [['123', '124'], { ...batch(['123', '124'], 3900), slots: 3900 }, 'MAX_CAPACITY'],
    [['123'], { ...batch(['123'], 4000), slots: 4000 }, 'MAX_CAPACITY']
  ]) {
    const tf2 = stocked(ids, { slots: request.slots ?? 300 });
    await assert.rejects(useExpanders(tf2, request), new RegExp(error));
    assert.deepEqual(tf2.calls, []);
  }
});

test('a partial last expander is allowed when it still adds capacity', async () => {
  const tf2 = stocked(['123'], { slots: 3950 });
  const result = await useExpanders(tf2, batch(['123'], 3950), { pollMs: 2 });
  assert.equal(result.used, 1);
  assert.deepEqual(tf2.calls, [['123', 3950]]);
});
