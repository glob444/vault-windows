const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '../..');
// macOS runs python3. Windows has no real python3 command (only a Store stub), so its test
// runner names the interpreter in VAULT_PYTHON.
const python = process.env.VAULT_PYTHON || 'python3';
test('packaged extension versions follow content changes and preserve the extension identity', () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'vault-package-test-'));
  try {
    const source = path.join(directory, 'source'), output = path.join(directory, 'output');
    fs.cpSync(path.join(root, 'Resources/LoginAssist'), source, { recursive: true });
    const original = JSON.parse(fs.readFileSync(path.join(source, 'manifest.json')));
    const pack = () => {
      const result = spawnSync(python, [path.join(root, 'scripts/package-login-assist.py'), source, output], { encoding: 'utf8' });
      assert.equal(result.status, 0, result.stderr);
      const manifest = JSON.parse(fs.readFileSync(path.join(output, 'manifest.json')));
      assert.equal(manifest.key, original.key);
      assert.equal(manifest.version.split('.').length, 4);
      assert.ok(manifest.version.split('.').every(part => Number(part) >= 0 && Number(part) <= 65535));
      assert.deepEqual(fs.readFileSync(path.join(output, manifest.background.service_worker)), fs.readFileSync(path.join(source, 'background.js')));
      return manifest;
    };
    const initial = pack();
    assert.deepEqual(initial.content_scripts[0].js, ['identity.js', 'capture.js']);
    assert.equal(initial.content_scripts[0].css, undefined);
    assert.equal(fs.existsSync(path.join(output, 'content.js')), false);
    assert.equal(fs.existsSync(path.join(output, 'content.css')), false);
    assert.equal(initial.permissions.includes('cookies'), false);
    fs.writeFileSync(path.join(output, 'launcher.js'), '// obsolete page launcher');
    assert.deepEqual(pack(), initial);
    assert.equal(fs.existsSync(path.join(output, 'launcher.js')), false);
    fs.appendFileSync(path.join(source, 'capture.js'), '\n// changed content fixture\n');
    const contentChanged = pack();
    assert.notEqual(contentChanged.version, initial.version);
    fs.appendFileSync(path.join(source, 'background.js'), '\n// changed worker fixture\n');
    const workerChanged = pack();
    assert.notEqual(workerChanged.version, contentChanged.version);
    assert.notEqual(workerChanged.background.service_worker, contentChanged.background.service_worker);
  } finally { fs.rmSync(directory, { recursive: true, force: true }); }
});
test('the brand extension packages with its own file list and no access to Vault', () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'vault-package-test-'));
  try {
    const source = path.join(root, 'Resources/BrowserBrand');
    const result = spawnSync(python, [path.join(root, 'scripts/package-login-assist.py'), source, directory, 'brand.js'], { encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
    const manifest = JSON.parse(fs.readFileSync(path.join(directory, 'manifest.json')));
    assert.deepEqual(fs.readdirSync(directory).sort(), [manifest.background.service_worker, 'brand.js', 'manifest.json'].sort());
    assert.match(manifest.background.service_worker, /^background-[a-f0-9]{20}\.js$/);
    assert.deepEqual(manifest.permissions, ['declarativeNetRequest', 'debugger']);
    assert.equal(manifest.externally_connectable, undefined);
    // Vault's start page reads the browser's own answer, so the page fallback stays out of it.
    assert.deepEqual(manifest.content_scripts[0].exclude_matches, ['http://127.0.0.1/browser/capture*']);
    assert.equal(manifest.content_scripts[0].world, 'MAIN');
  } finally { fs.rmSync(directory, { recursive: true, force: true }); }
});
