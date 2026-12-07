const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const file = path.join(__dirname, '../../Resources/BrowserBrand/brand.js');
const { brandList } = require(file);
const names = list => list.map(entry => `${entry.brand} ${entry.version}`).join(' | ');
const native = (major, full = String(major), grease = 'Not?A_Brand') => [{ brand: grease, version: full === String(major) ? '24' : '24.0.0.0' }, { brand: 'Chromium', version: full }];

test('adds Google Chrome where regular Chrome of the same version puts it', () => {
  // 152 is Vault's browser. 158 is the order a current Chromium browser showed for its own brand.
  assert.equal(names(brandList(native(152))), 'Chromium 152 | Not?A_Brand 24 | Google Chrome 152');
  assert.equal(names(brandList(native(158, '158', 'Not.A/Brand'))), 'Chromium 158 | Not.A/Brand 24 | Google Chrome 158');
  assert.equal(names(brandList(native(152, '152.0.7977.82'))), 'Chromium 152.0.7977.82 | Not?A_Brand 24.0.0.0 | Google Chrome 152.0.7977.82');
  const orders = new Set();
  for (let major = 150; major < 156; major++) {
    const list = brandList(native(major));
    assert.deepEqual(list.map(entry => entry.brand).sort(), ['Chromium', 'Google Chrome', 'Not?A_Brand']);
    orders.add(list.map(entry => entry.brand).join());
  }
  assert.equal(orders.size, 6);
});
test('leaves a list alone that already has a brand or is not Chromium', () => {
  assert.equal(brandList(brandList(native(152))), null);
  assert.equal(brandList([{ brand: 'Firefox', version: '140' }, { brand: 'Other', version: '1' }]), null);
  assert.equal(brandList([{ brand: 'Chromium', version: 'x' }, { brand: 'Other', version: '1' }]), null);
  assert.equal(brandList(undefined), null);
});
function page(brands) {
  class NavigatorUAData {
    get brands() { return brands; }
    async getHighEntropyValues() { return { brands, fullVersionList: native(152, '152.0.7977.82'), platform: 'macOS' }; }
    toJSON() { return { brands, mobile: false, platform: 'macOS' }; }
  }
  const data = new NavigatorUAData(), window = {};
  vm.runInNewContext(fs.readFileSync(file, 'utf8'), { window, navigator: { userAgentData: data }, Object, Reflect, Proxy, Array, parseInt });
  return data;
}
test('in a page it changes the brand lists and nothing else', async () => {
  const data = page(native(152));
  assert.equal(names(data.brands), 'Chromium 152 | Not?A_Brand 24 | Google Chrome 152');
  assert.ok(Object.isFrozen(data.brands));
  const high = await data.getHighEntropyValues(['fullVersionList']);
  assert.equal(names(high.brands), 'Chromium 152 | Not?A_Brand 24 | Google Chrome 152');
  assert.equal(names(high.fullVersionList), 'Chromium 152.0.7977.82 | Not?A_Brand 24.0.0.0 | Google Chrome 152.0.7977.82');
  assert.equal(high.platform, 'macOS');
  assert.deepEqual(JSON.parse(JSON.stringify(data)), { brands: brandList(native(152)), mobile: false, platform: 'macOS' });
});
test('in a page the browser already covers it does nothing', () => {
  const list = brandList(native(152)), data = page(list);
  assert.equal(data.brands, list);
  assert.equal(Object.getOwnPropertyDescriptor(Object.getPrototypeOf(data), 'brands').get.toString().startsWith('get brands'), true);
});
