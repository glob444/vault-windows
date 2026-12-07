'use strict';
// Chrome for Testing names only "Chromium" as its brand. Regular Chrome adds a
// "Google Chrome" entry with the same version, placed by the major version.
(() => {
  const ORDERS = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
  function brandList(list) {
    if (!Array.isArray(list) || list.length !== 2) return null;
    const chromium = list.find(entry => entry.brand === 'Chromium'), grease = list.find(entry => entry.brand !== 'Chromium');
    const major = parseInt(chromium?.version, 10);
    if (!chromium || !grease || !(major > 0)) return null;
    const order = ORDERS[major % 6], out = [];
    out[order[0]] = { brand: grease.brand, version: grease.version };
    out[order[1]] = { brand: 'Chromium', version: chromium.version };
    out[order[2]] = { brand: 'Google Chrome', version: chromium.version };
    return out;
  }
  if (typeof importScripts === 'function') { self.vaultBrandList = brandList; return; }
  if (typeof window === 'undefined') { module.exports = { brandList }; return; }
  // In a page: covers a tab the background has not reached yet. Once it has,
  // the browser itself reports three brands and none of this runs.
  const data = navigator.userAgentData;
  if (!data || !brandList(data.brands)) return;
  const proto = Object.getPrototypeOf(data), getter = Object.getOwnPropertyDescriptor(proto, 'brands');
  const fix = (values, keys) => { for (const key of keys) if (values[key]) values[key] = brandList(values[key]) || values[key]; return values; };
  const wrap = (fn, apply) => new Proxy(fn, { apply });
  Object.defineProperty(proto, 'brands', { ...getter, get: wrap(getter.get, (target, self) => {
    const list = Reflect.apply(target, self, []), changed = brandList(list);
    return changed ? Object.freeze(changed) : list;
  }) });
  proto.getHighEntropyValues = wrap(proto.getHighEntropyValues, async (target, self, args) => fix(await Reflect.apply(target, self, args), ['brands', 'fullVersionList']));
  proto.toJSON = wrap(proto.toJSON, (target, self) => fix(Reflect.apply(target, self, []), ['brands']));
})();
