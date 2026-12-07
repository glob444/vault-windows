# Vault

Native macOS authenticator and account notebook for Multibot Manager. Spec: `../docs/vault/DESIGN.md`.

- `Sources/VaultCore` — encrypted storage, Steam clients, proxy routing, Steam Guard math, and imports.
- `Sources/VaultTransport` — an in-memory libcurl transport linked to macOS's system library.
- `Sources/VaultApp` — SwiftUI menu bar app + main window.
- `scripts/build-app.sh` — builds and verifies `build/Vault.app` using a valid signing identity; never falls back to ad hoc signing. If `/Applications/Vault.app` exists, it is replaced with the new build so Spotlight and Finder never open an old copy.

```
swift test
scripts/build-app.sh && open build/Vault.app
```

Data lives encrypted (ChaCha20-Poly1305) in `~/Library/Application Support/Vault/`; the key lives only in the Keychain. Import maFiles or add accounts from the + menu in the main window.

Before replacing `vault.bin`, Vault keeps its previous encrypted version in
`~/Library/Application Support/Vault/backups/vault-<ISO timestamp>.bin`. The newest
ten backups are retained with owner-only permissions and require the same Keychain
key to decrypt. These are document backups; attachment blobs are stored separately.

Unlock refuses to create a replacement key when saved data exists, or an empty
vault when a master key or any saved files remain. A missing document or corrupt
document/history leaves the app locked with a recovery error. Older vaults without
history remain supported. Only a new, empty storage
location without a master key is initialized, after the new key is read back
from Keychain. Key lookup explicitly supports both the existing login Keychain
and Apple's data-protection Keychain, matching the stores used during creation
([Apple's Keychain implementations](https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains)).

Encrypted document, history, attachment, and backup writes flush staged bytes
with fsync and macOS F_FULLFSYNC where supported, verify them before replacement,
then flush the directory and verify the installed bytes. A temporary encrypted
recovery link preserves the previous file through that verification; failed
commits restore it. Backup rotation happens only after a successful save. This
improves power-loss durability without guaranteeing recovery from hardware failure.
Backups still require the original Keychain key; keep a passphrase-protected
`.vaultexport` archive separately for recovery if that key is lost.

**Recover or reset…** is available on the locked screen. In the main window,
**Import .vaultexport / reset…** opens the same flow; choosing a single archive
in **Import files…** or dropping it onto Vault also opens it. Restore reads the
passphrase-protected archive first and shows its account/attachment counts and
export date. Type **RESTORE** and authenticate with Touch ID or the Mac password
to replace the active vault. This is a full replacement, not an account merge.
Account fields (including wallet codes), groups, archived status, maFiles and
included attachments are restored. History, pending setups, browser sessions
and proxy settings are absent from the export format; configure Network again
before signing into restored accounts. Restored accounts default to direct
connections, as stated in the confirmation screen.

Restore verifies a separate encrypted store, then atomically installs it. It
reuses a surviving readable master key, or creates and reads back a new key if
the original is missing. Existing local data and account inboxes move to dated
**Before Recovery** folders outside the active store. Close account browsers
before proceeding. Failed archive validation or staging leaves active files
alone; a failed installation attempts to restore the original directory.

**Start new vault** requires typing **RESET** and fresh Mac authentication. It
moves local files/inboxes aside, deletes Vault's master-key items from both
Keychain stores, and creates a verified empty vault with a new key. This makes
old encrypted files unusable with the new key, including copied backups; it is
not a secure deletion of the retained local files. Passphrase-protected exports
remain usable. Both actions finish locked and show the retained folders. The
separate persistent Vault Test app exposes the same controls using only its own
store, inbox and `local.vault.testing` Keychain item. Its regular unlock remains
passwordless; destructive recovery still asks for Mac authentication. Disposable
test sessions do not expose recovery controls.

Account drop folders match logins, SteamIDs, or the UUID fallback for accounts
without either identifier. Files for another login, existing values, partial
conflicts, and failed saves stay on disk, with filenames and reasons in the status
message. Kept files are skipped by later scans during the same app session; moving
a file to the correct account folder gives it a new path to scan. Multi-account
sheets use the normal importer and retain their originals. Duplicate logins are
blocked, including archived accounts; existing duplicates are warned about without
merging their data.

Press ⌘V on an account to attach a copied screenshot, image, or Finder file as an
encrypted attachment. Images are saved as PNG. Pasting text still goes to the
focused field, so notes and fields paste as before.

Account changes are recorded in a separate encrypted `history.bin`, using the same
Keychain key. The History tab restores earlier versions, including passwords,
Steam Guard material, fields, and attachment references. Typing is coalesced into
one history entry after two seconds of inactivity; selection changes, closing a
window, locking, and normal app termination flush pending edits immediately.
Session refreshes do not create history entries. Three rotating copies of
`history.bin` are kept in `backups/`, independently of the ten `vault.bin` backups.
History is excluded from account exports.

Deleting an account requires Touch ID or the Mac account password, then a
confirmation. The account moves to **Deleted**, retaining its attachment files.
**Restore** preserves the account UUID and rejects a conflicting live login.
**Delete forever** requires fresh authentication and removes that deleted account's
current history and attachment files no longer referenced anywhere else. Existing
rotating backups remain until they rotate out.

History is retained indefinitely by default. Settings offers optional 90-day or
365-day retention for deleted accounts, applied at the next authenticated unlock.
**Clear history…** requires authentication and confirmation; it removes edit
versions while retaining deleted-account snapshots. Removing an attachment in the
editor only removes its current reference. Unreferenced blobs are collected after
clearing history or permanently deleting accounts.

Builds default to this Mac's Apple Development certificate, pinned by fingerprint
in the build script. This keeps the Keychain team identity stable across changes.
The first launch after switching from the old self-signed `Vault Dev` certificate
may need Keychain approval; choose Always Allow for Vault to remember it. Normal
Touch ID unlocking remains enabled. If the development certificate expires or is
removed, builds stop rather than silently changing signing identities. On another
Mac, use `VAULT_SIGNING_IDENTITY='exact identity name or fingerprint' scripts/build-app.sh`
with an installed Apple-issued identity.

## Proxy routing

Open **Settings → Network** for the global default. In an account, open
**Network** and select **Use global**, **Direct / off**, or **Custom proxy**.
HTTP CONNECT, HTTPS CONNECT, and SOCKS5 proxies support separate username/password
fields. SOCKS5 always uses remote DNS (`socks5h`). Existing vaults default to proxy
off. Saving a disabled proxy keeps its endpoint for later use.

Global off affects inheriting accounts; custom account proxies remain enabled.
An explicit **Direct / off** account override allows direct traffic even when the
global proxy is enabled. The editor states this and shows the override count.
Draft edits do not change routing until **Apply changes** succeeds. **Test saved
proxy** sends a clock request to Steam through the saved route; it never tests a
direct route or claims to verify the proxy provider's public exit IP.

**Separate IP for each account** (Settings → Network) is for providers with
sticky ports, where every port of one gateway keeps its own exit IP. When on,
each account set to **Use global** connects to the global proxy on its own port
from the range you enter; the port is saved with the vault and never shared or
moved. New accounts get the next free port when they are saved. An account
without a port (the range is full) is blocked instead of sharing one. Requests
that belong to no account, such as Steam's clock, keep the proxy's own port.
Custom and direct accounts are unaffected. Because such an IP changes every so
often, Vault asks where the port exits each time that account's browser opens.
Vault cannot promise that the provider never gives two ports the same IP.

When a proxy is required, Vault's sign-in, token refresh, confirmation list,
approve/deny, and detail requests either use that proxy or fail. TLS verification
is required, redirects are not followed, and no direct retries, PAC rules, bypass
lists, pooled direct connections, or QUIC/UDP paths are used. Proxy credentials
are kept in the encrypted document; they are not put in command arguments,
environment variables, UserDefaults, or account exports. The transport explicitly
overrides environment proxy bypasses using [libcurl's NOPROXY option](https://curl.se/libcurl/c/CURLOPT_NOPROXY.html)
and selects [remote DNS for SOCKS5](https://curl.se/libcurl/c/CURLOPT_PROXY.html).

Vault makes no Steam requests until unlock has loaded the encrypted policy.
Shared clock sync uses the global proxy; if only account proxies are enabled,
shared sync is paused and Guard codes use the Mac's clock plus any previously
synced offset. Offline code generation continues to work without connectivity.
Remote confirmation icons, images, stylesheets, and fonts are disabled; detail
HTML uses an offline WebKit renderer with both CSP and a network content blocker.

**Account Chrome browsers use the account's saved proxy.** Vault runs an
account-scoped loopback SOCKS5 relay backed by libcurl, supporting HTTP CONNECT,
HTTPS CONNECT, and authenticated SOCKS5. Credentials stay in memory, outside
Chrome arguments, extensions, and profile files. Chrome keeps destination TLS
end to end; the relay verifies HTTPS proxy certificates. Destination DNS goes to
the upstream proxy. Chrome has no direct fallback, disables QUIC and non-proxied
WebRTC UDP, and bypasses the proxy only for Vault's exact local connection page.
Keep Vault unlocked: locking or quitting stops the relays and blocks further
browser traffic. Reopening a page from Vault reconnects the route, restarting
that account's browser if its old proxy flags or local ports have changed.

**TF2 utilities use the saved account route through a restricted Steam relay.**
The Node helper runs under `sandbox-exec` with an empty environment, no file
writes, and network access only to its loopback relay. The relay accepts only
Steam destinations. Close affected account
browsers before changing their network route, and finish/cancel running Steam or TF2 operations before applying
settings. Vault checks actual browser processes and waits for retiring TF2
workers to exit; an unsuccessful apply leaves the saved policy unchanged.
Policy changes invalidate old multi-step operations, and locking cancels active
transfers. Editing, importing, deleting, or restoring an account does not silently
reset its network rule.

These controls cover Vault's own connections. They do not route the separate
Steam desktop client, games, or independently opened browsers, and are not a
system-wide VPN or firewall. A proxy endpoint that itself forwards directly from
this Mac will still have this Mac's public exit IP.

Security checks use local TLS/proxy fixtures with no outbound connections:

```sh
NO_PROXY='*' no_proxy='*' swift test
```

The suite exercises HTTP/HTTPS and authenticated SOCKS5 tunnels, remote DNS,
unreachable/rejecting proxies, bad credentials, dropped tunnels, TLS failures,
redirects, IPv4/IPv6 direct-connection sentinels, policy transitions, browser/TF2
blocking, encrypted persistence, and WebKit resource blocking.

## Account browsers

Choose **+ → Create Steam account** to open Steam’s signup in a fresh, isolated
Chrome profile. Vault creates an encrypted draft and automatically saves the
email address, country of residence, login name, password, and parental email
when that optional field is used. The signup card shows the saved values, masks
the password, and provides reveal/copy controls. Complete Steam’s CAPTCHA,
email verification, and final submission yourself.

The capture follows the email-verification redirect to the final signup form.
After submission, a matching signed-in login and SteamID64 promote the draft into
the normal account fields. From then on the same browser also auto-saves the
details it shows, such as the Web API key or the trade URL, exactly as a browser
opened from Vault does; it does not need to be closed and reopened first.
Autofill and the toolbar popup reconnect when the browser is next opened from Vault.
Failed signup attempts remain drafts. If automatic
sign-in is unavailable, **Keep captured details as an account** retains the values
and explicitly leaves signup unverified. Duplicate logins or SteamIDs never
overwrite existing accounts. After finishing signup, click **Add SDA / Steam
Guard** on the capture card. Vault promotes the captured credentials and signs in
with them to start authenticator setup. The same button is available on any
account with a saved login and password and no imported authenticator.

Steam may request an email sign-in code, phone verification, and an activation
code. Vault guides these steps, saves the new authenticator secrets and recovery
code encrypted **before** activation, and keeps pending setup when the sheet is
closed or Vault locks. **Resume SDA setup** reuses the saved authenticator.
Before activation, Vault reads the encrypted file back, checks that the maFile
and revocation code match, shows that code, and asks you to re-enter the copy you
saved. **Save maFile backup…** writes a separate file and verifies its contents.
**Vault Test** now keeps its encrypted accounts, signup drafts, pending setups,
history, and attachments across launches in `~/Library/Application Support/Vault Test`.
Its separate login-Keychain key (`local.vault.testing`) allows passwordless access
without opening the normal Vault. It reports storage/key errors without replacing
saved data with an empty vault. The normal Vault retains its own storage, Keychain
key, and unlock protection. Explicit `--disposable` or `--test-seed` launches are
temporary fixtures; only those require a maFile backup before activation because
their encryption key is discarded on quit.
After activation, codes, confirmations, and SDA-compatible maFile export work as
for an imported authenticator. Existing authenticators can still be imported;
setup does not remove or replace one already linked to Steam.

Enrollment follows [SDA’s setup flow](https://github.com/Jessecar96/SteamDesktopAuthenticator/blob/master/Steam%20Desktop%20Authenticator/LoginForm.cs)
and its [SteamAuth linker](https://github.com/geel9/SteamAuth/blob/master/SteamAuth/AuthenticatorLinker.cs),
using Vault’s account-specific network route. Tokens and verification codes stay
in request bodies. Protocol and setup tests use synthetic responses and disposable
encrypted stores; they do not enroll real Steam accounts.

Keep Vault unlocked. **Open / reconnect signup** reconnects the original signup
tab when it is still open, or opens signup again in that draft’s own profile.
**Stop capture** closes that profile and keeps the encrypted draft. Locking,
closing the browser, or restarting Vault revokes capture; saved drafts remain.
Reloading an empty form does not erase previously saved values. Signup saves use
the private native bridge, never the HTTP listener, URLs, logs, or extension
storage. Only the explicitly connected top-level signup tab may submit these
allowlisted fields. Confirmation fields are not duplicated, and CAPTCHA answers,
email-verification tokens, cookies and arbitrary page contents are not captured.

The field selectors follow Steam’s [signup page](https://store.steampowered.com/join/)
and its [public signup script](https://store.akamai.steamstatic.com/public/shared/javascript/joinsteam.js).
Tests use fake account details and intercepted Steam pages:

```sh
swift test --filter SteamRegistrationTests
.build/tf2-runtime/node --test Tests/BrowserExtensionTests/*.test.cjs
VAULT_TEST_CHROME='/path/to/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing' \
  .build/tf2-runtime/node Tests/BrowserExtensionTests/signup-chrome-smoke.cjs
```

Auto-save is always on for an account with a valid SteamID64 and login name.
Open a page from **Utilities → Quick links** (Steam API key, Redeem wallet code,
Buy backpack expanders with a quantity of 1 to 10, backpack.tf API key & access
token, Trade URL, Profile, Activate game key) or from **Misc**. The extension reads
Trade URL, API key, Profile URL, Wallet code, Game key, backpack.tf API key and
backpack.tf access token when they appear on the page, and shows a save
confirmation for each one; the backpack.tf key and token each get their own card. It never adds banners or controls to Steam. The card’s **Saved in Vault**
section shows saved URLs and offers reveal/copy controls for keys and codes.
Existing values, conflicts, and failures have distinct
messages; a save failure never displays a success confirmation.
It also captures supported pages opened in new tabs in that account’s isolated
browser profile, and notices a trade URL changed while the page remains open.

This uses the browser’s signed-in Steam account and does not require Vault’s
confirmation session, request pages in the background, or create API keys.
The signed-in account’s own trade URL, existing API key, profile link,
successfully redeemed wallet codes, activated game keys, and existing backpack.tf
credentials are supported. The extension checks the account identity and page before sending
one validated detail to Vault’s local listener; it never sends page HTML.
The existing [Steam API key page](https://steamcommunity.com/dev/apikey) and
[trade privacy page](https://steamcommunity.com/my/tradeoffers/privacy) provide
these values ([reference implementation](https://github.com/DoctorMcKay/node-steamcommunity/wiki/SteamCommunity)).

**backpack.tf API access** opens `https://next.backpack.tf/account/api-access`.
Capture reads the existing API Key and Access Token cards independently and verifies
the SteamID in the signed-in header or its account-menu profile link. If the header
shows a display name, open the account menu once to expose that link. Missing or
ambiguous identity prevents saving. Capture neither registers nor regenerates keys,
and never requests a page or changes its fields. Only the exact HTTPS API-access
page on `backpack.tf` or `next.backpack.tf` is accepted; other pages, frames, and
subdomains cannot save these fields. Both values are separate encrypted secret
fields, included in normal account exports and save receipts.

Details use the usual encrypted account fields, copy/export controls, and undo
history. API keys, wallet codes, and game keys are secret fields. Existing values are kept unless **Update
existing values** is enabled; unavailable or removed page values never erase
saved details. Duplicate matching labels require cleanup before auto-save.
The feature starts off for existing and new accounts.

**Buy backpack expanders**, **Redeem wallet code**, and **Activate game key** are available in every
account’s browser menu and the browser card. They open the selected account’s
isolated Chrome profile, at the [backpack expander purchase page](https://store.steampowered.com/buyitem/440/5050/1)
[Steam Wallet redemption page](https://store.steampowered.com/account/redeemwalletcode),
and [game activation page](https://store.steampowered.com/account/registerkey).
The shortcuts work even when auto-save is off.
Links open new tabs in the account’s existing Chrome window; a window is created
only when the profile has no open window. Ordinary clicks, middle-clicks, and
Command-clicks work on the shortcut buttons. Right-click offers **Open in new tab**
and **Copy link**. A trackpad gesture mapped to middle-click works the same way.
Opening another tab preserves the same account’s browser session.

Wallet capture remembers the code only when you submit Steam’s redemption form.
It waits for Steam’s success dialog and cleared code field, following the
[public redemption script](https://store.akamai.steamstatic.com/public/javascript/redeemwalletcode.js).
Each confirmed code becomes a dated **Wallet code redeemed** field; new codes
never replace earlier ones, and duplicate codes are ignored. Typing a code,
address setup, CAPTCHA failures, and already-redeemed errors do not save it.
If Vault cannot save, keep the Steam page open and reconnect from Vault. Local
saves retry automatically with a bounded delay; errors appear in Utilities.
Pending codes exist only in that page’s memory and are cleared on navigation.

Game-key capture waits for Steam’s populated activation receipt, following its
[public activation script](https://store.fastly.steamstatic.com/public/javascript/registerkey.js).
Each success adds a secret **Game key activated** record with the date. Failed,
already-used, and already-owned results do not save a key as activated. Game keys
are also included in the Steam details export preset and survive export/import.

Keep Vault unlocked. After unlocking, changing these options, or eight hours of
browsing, open a page from Vault to reconnect. The extension keeps its separate
write-only capture grant in session memory and stores no captured values there.
Lock, account removal/identity changes, disabling the option, closing the account
browser, and proxy policy changes revoke the grant. Restart an already running
account browser once after upgrading to unload older scripts. This preserves its
cookies and saved passwords.

Use **Log in in browser** in an account's context menu or **Utilities** tab to open Steam's login page;
every other page and **Close account browser** are under **Misc** next to it. Every action
opens only that account's persistent profile. Profile, inventory, trade offers,
API key, profile settings, groups, account details, Community and login are supported. **Close account browser** stops processes
belonging to that profile without deleting its cookies or touching other profiles.

For automatic extension loading, install Google's **Chrome for Testing**, Stable
channel, for your Mac architecture, then use **Choose Chrome…** to select the app.
Official downloads: <https://googlechromelabs.github.io/chrome-for-testing/>.
This browser does not update itself; replace it with a current Stable release
periodically. Profiles remain in Vault's Application Support directory when the
browser is updated. Regular Chrome can also be selected, but Chrome 137+ requires
manual extension installation per profile: use **Show Vault browser extension**,
then Chrome's `chrome://extensions` → Developer mode → Load unpacked. Vault shows
a setup message rather than silently claiming autosave is active when the
extension is missing.

Profiles are stored in `~/Library/Application Support/Vault/Browser/Profiles/`,
keyed by the account's UUID so renaming an account doesn't lose its session.
The extension is copied to `~/Library/Application Support/Vault/Browser/LoginAssist/`.
The signed build fingerprints the extension's contents into its manifest version
and worker filename. This lets existing Chrome profiles activate updated code
after a browser restart without clearing cookies or other profile data. The
bootstrap allows up to 12 seconds for Chrome to register its worker on startup.
Browser sessions are separate from Vault's session used for confirmations.

### Browser brand

Chrome for Testing tells websites its brand is "Chromium". Regular Chrome says
"Google Chrome", so "Chromium" marks an account browser as unusual. With Chrome for
Testing, Vault loads a second extension, copied to
`~/Library/Application Support/Vault/Browser/BrowserBrand/`, that makes the browser
report the "Google Chrome" brand as well. Nothing else about the browser changes:
the version, operating system and device stay real. It is not loaded with regular
Chrome, which already reports this brand.

- The extension uses the browser's own override (`chrome.debugger`), so request
  headers, pages, frames, workers and service workers give the same answer. Vault
  starts the browser with `--silent-debugger-extension-api` so no "is being
  debugged" bar appears.
- Vault's start page waits up to 3 seconds for the brand before it opens Steam.
- An account stays signed in when the browser is updated to Chrome 158. Chrome 158
  gives a browser with its own profile folder a new cookie key and deletes cookies
  saved under the old one. Vault turns that off with
  `--disable-features=KeychainKeyProviderUserDataDirProtection`, so cookies keep
  using the "Chromium Safe Storage" keychain key, as they did before 158.
- An account's tabs and session cookies come back after **Close account browser**.
  Chrome 158 needs two things for that. Vault starts the browser with
  `--restore-last-session`, and it closes the browser with `SIGINT`, which Chrome
  treats as a normal quit. Chrome 158 saves no tabs when it gets `SIGTERM`. Vault
  asks the browser itself to quit and lets it stop its own helper processes, so
  cookies set just before the close are written out. A browser that has not quit
  after 2 seconds is stopped by force, and its tabs may then not come back.
  Chrome reopens those tabs before any extension runs. The
  extension therefore blocks page loads until it has started, sets the brand on each
  reopened tab, and then loads the tab once. A reopened tab can show a "blocked"
  page for a moment first. If the extension never starts, pages in that browser stay
  blocked. Vault copies the extension again the first time it opens a browser after
  it starts, so close that browser, restart Vault and open the browser again.

Known gaps:

- Shared workers still report "Chromium". Dedicated workers and service workers
  report "Google Chrome".
- In a tab opened by a page (a link that opens a new tab) or by hand (a new tab
  with a typed address), worker requests carry the brand header until the tab goes
  to another page. Regular Chrome sends no brand header on worker requests. The
  value is correct.
- The brand carries the browser's real version number. An old Chrome for Testing
  reports an old "Google Chrome" version, so keep it current.

The live test opens Chrome for Testing with Vault's launch flags and both
extensions, and reads the brand back from local pages only:

```sh
VAULT_TEST_CHROME='/path/to/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing' \
  .build/tf2-runtime/node Tests/BrowserExtensionTests/brand-chrome-smoke.cjs
```

It checks a new profile and then reopens that profile 3 times, each time also
opening a tab by hand, and checks that the old tabs and a session cookie come back. Set `VAULT_BRAND_REOPENS=30` to reopen it 30 times.

Vault’s **password manager extension** uses the account already bound to each
isolated Chrome profile. Opening a Steam page from that account in Vault authorizes
one automatic login fill in the launched tab, including a redirect to Steam login.
The authorization expires after two minutes and works with autosave disabled.
Existing input is left alone, and ordinary visits without a Vault launch do not
autofill. A native **Vault Autofill** card automatically appears at the bottom-right
of the foreground account browser while Vault is unlocked and connected. It shows
the bound account and enables **Autofill login** or **Autofill code** when the active
Steam page has the matching form. On sites such as backpack.tf it prompts you to
choose **Sign in through Steam** first. The chevron minimizes the card. Save receipts
appear in the same card. It hides in other applications and on lock or disconnection.
Chrome’s Extensions menu → **Vault Password Manager** also offers the same controls;
pin it for quick access. The native card adds no UI to the website’s document.
The popup shows the bound account and offers **Autofill login** and **Autofill code**;
there is no second account picker. Changing the selection in Vault does not change
another profile’s binding.

The popup also shows **Save receipts** with the account label, Steam login, detail
type, time, and full saved value. A toolbar checkmark flags a successful save; an
exclamation mark flags a result needing review. If Vault keeps an existing value,
the receipt separates **Saved in Vault** from **Detected on Steam · Not saved**.
Trade URLs, API keys, profile URLs, confirmed wallet codes, and activated game keys
use the same layout. The latest 20 receipts last for the unlocked session; saved
fields remain encrypted in Vault. Receipt values are read over the account-bound
native channel only while the popup is open, never stored by the extension or sent
back to the Steam page. Locking or revoking the account clears the receipts.

A save also displays a native Vault receipt over the bottom-right corner of that
account's Chrome window. It shows the account and full value immediately, without
opening the toolbar popup. The card does not take keyboard focus and disappears
when another app or account browser is in front and returns when you switch back.
It stays until you use Close, another receipt replaces it, or Vault locks or revokes
the account connection. Copy buttons copy the shown values.
The overlay is a separate macOS panel and adds nothing to Steam's document.

**Autofill login** fills an unambiguous login form on Steam’s HTTPS login pages and
leaves Sign in to you. If the form already names another account, clear it first.
**Autofill code** is the primary action on a matching Steam Guard screen. Choose
**Enter a code instead** yourself if Steam shows mobile approval, then open the
Vault corner card or extension popup and click **Autofill code**. It checks the account name and fills a
fresh code only after that click. Opening the popup does not fetch a code or click
Steam’s controls. Steam may continue automatically
when its last code field is filled. Codes near expiry require another click.
Vault does not submit sign-in, purchase, or redemption forms.

The extension uses Chromium **Native Messaging** with a signed `VaultBrowserBridge`
helper installed only in that account profile’s `NativeMessagingHosts` directory.
The helper has no vault or Keychain access. It relays a bounded request to the
running app over a private Unix socket. Vault validates a separate eight-hour
account grant, lock state, account identity, and Steam login URL. The extension
pins the target tab and document and checks the form again before filling.
Automatic launches exchange a one-time native-validated launch grant for a
short-lived fill grant. Only the launched tab can use it, once. The loopback
bootstrap never receives credentials or the fill grant.
Passwords/shared secrets are never stored in extension storage or sent via HTTP;
Login filling sends only the requested password or current Guard code across the
native connection. Signup uses its separate write-only grant to save entered details.
The helper’s private configuration contains a revocable grant, not credentials.
Locking Vault, editing credentials, closing the account browser, or changing proxy
policy revokes access. Reopen a page from Vault to reconnect after unlocking or
expiry. Account browsers already open during an upgrade need one restart to load
the updated extension; their cookies and saved passwords are preserved.

Chrome’s own password manager remains available through **Chrome passwords**.
Those saved passwords are managed separately from Vault. Vault does not read or
transfer Chrome’s cookies or saved passwords. Steam session cookies remain in
that account’s profile, so later visits may already be signed in.

Autosave remains read-only: its scripts do not modify Steam’s DOM, submit forms,
or call Steam endpoints. Save notices appear in native Vault and its toolbar popup, outside Steam's page. Its separate local
HTTP listener accepts only capture and capture-status requests, never credentials.
The extension’s user-requested filling uses ordinary JavaScript field writes and
input/change events; Native Messaging is local transport, not an invisibility or
Steam enforcement guarantee.

The listener binds only `127.0.0.1` on an ephemeral port. A write-only capture
capability travels in a URL fragment on the local bootstrap page and is removed
before navigating to Steam. It is bound to the account UUID, login name,
SteamID64, extension origin, and action URL. Native Vault keeps only salted token
hashes; the extension keeps its grant in session memory and never stores
captured values there. The observed account must match before a value is saved.
Status-only requests can report a mismatch without sending another account’s
values. Locking Vault revokes captures but does not sign out or close Chrome.

## Utilities and TF2 backpack expanders

Export also offers **Quick info**: select login, password, SteamID64, trade URL,
Steam API key, profile URL, wallet codes, game keys, shared secret, identity secret, revocation code,
device ID, and/or maFile. Presets cover login details, Steam details, Steam Guard,
and maFiles only. Steam details use the saved account fields, including values
auto-saved from the browser. Availability is shown for the chosen
account or group. Text files contain only selected fields; maFiles retain their
complete saved Guard data. Missing values are reported, and attachments are not
read by this mode. **Copy selected** includes the same checked fields. Full folders
and encrypted archives also include the trade URL, API key, profile URL, wallet codes, and game keys in
the account’s fields.
**Copy selected** copies the checked items without choosing a destination. One
field from one account copies its raw value (or raw maFile JSON); multiple items
are labeled. Copying uses Vault's existing clipboard-clearing preferences.

Account information remains the default details tab, including login, password,
SteamID64, Guard details, custom fields, attachments, and notes. **Utilities** holds
the backpack tool, account browser, and quick file/SteamID actions.

Select an account → **Utilities** → **Check backpack**. Vault reports the live TF2
capacity, occupied/free slots, account type, and owned expanders. Choose
**All** usable expanders or a **Specific amount**; expanders that would pass the
4,000-slot limit are left unused. **Review & use…** shows the account, exact item
IDs, capacity change, and consumption warning. Vault uses the chosen expanders only
after that confirmation, one at a time in one Steam session: every item is checked
first, each use must be confirmed by Steam before the next is sent, and the first
problem stops the batch with no retry, reporting how many were used. It never buys
items. Each expander adds 100 slots, capped at 4,000 ([Steam item description](https://steamcommunity.com/market/listings/440/Backpack%20Expander)).

This follows [TF2Autobot's GC use-item flow](https://github.com/TF2Autobot/tf2autobot/blob/master/src/classes/TF2GC.ts),
using `steam-user` 5.3.0 and `@tf2autobot/tf2` 1.4.0. Chrome, browser cookies, and
Vault's web-confirmation session are not involved. A temporary Steam client signs
in using the selected account's saved login/password and fresh Steam Guard code,
verifies its SteamID64, and connects to the TF2 item server. An active game/bot
session elsewhere is not forcibly displaced. Email-code challenges report an
explicit error rather than pretending the backpack is empty.

Every operation has a 90-second sign-in deadline, plus 30 seconds per expander when using them, and logs off after completion. Credentials
travel only over private process pipes. The helper disables session persistence,
auto-relogin, and inherited Node configuration. Vault lock, account deletion, or
credential changes cancel the helper and clear its in-memory backpack state.

Consumption rechecks ownership, item definition 5050, and the reviewed capacity
against the fresh GC inventory. Success requires removal of that exact item **and**
an observed capacity increase. There are no automatic mutation retries: a timeout
or interrupted use is reported as uncertain and requires a new check.

`scripts/build-app.sh` runs `scripts/prepare-tf2.sh` to prepare pinned dependencies
and a checksum-verified official Node 24.20.0 runtime for the Mac's architecture.
The runtime and libraries are bundled and signed with Vault; no separate Node
installation is needed. The initial build requires internet access. Package and
runtime licenses ship with the app. Update pins/checksums deliberately when upgrading.

Validation:

```
.build/tf2-runtime/node --test Tests/TF2UtilityTests/*.test.cjs
swift test --filter BackpackWorkerTests
```

Tests use simulated Steam/TF2 sessions and disposable helper processes. A live
Steam sign-in and real item consumption must be checked separately with the user's
chosen account; automated tests never use real account credentials or items.

## Confirmation details

Click a confirmation card’s title or **View details** to inspect Steam’s full
confirmation page in the same account-specific window. The back arrow returns to
the list. Confirm and revoke controls use a shared action bar in both views.

The details request uses the selected account’s mobile session and identity-secret
signature (`mobileconf/detailspage/{id}`, `details` tag). The viewer uses a separate,
ephemeral WebKit store without authentication cookies. Scripts, forms, frames and
navigation are blocked; Steam images/styles may load. Mutations are only available
through Vault’s native buttons, and detail-view buttons wait for the page to load.
Locked, removed, or changed confirmations cannot receive a stale details response.

`swift test --filter ConfirmationDetailsTests` checks request bindings, valid HTML
and JSON responses, missing details, expired sessions, and the passive page policy.

## Settings

The gear button in the footer and the standard **Settings…** command (⌘,) open
Security, General, and Browser preferences, including while Vault is locked.

- **Security:** inactivity auto-lock (1–60 minutes or Never), lock on system/display
  sleep or user switching, clipboard expiry (15–120 seconds or Never), and clipboard
  clearing on lock. Idle time measures interaction with Vault, using a monotonic
  clock. Clipboard clearing checks ownership via the pasteboard change count and
  never clears a newer copy from another app.
- **General:** macOS launch at login, System/Light/Dark appearance, persistent Dock
  visibility, hiding codes in account lists, and selecting versus copying on click.
- **Browser:** detected/missing browser status, selection, and automatic detection.

Preferences persist separately from account secrets in UserDefaults. Existing
behavior is preserved initially: auto-lock and clipboard expiry are Never, sleep
locking is off, codes remain visible, and account clicks copy codes. Login-item
status comes directly from SMAppService; registration only changes when its toggle
is used. A macOS approval requirement is shown as pending rather than enabled.
Locking invalidates outstanding authentication/confirmation results and shuts down
browser-assist and backpack helpers through the existing lock path.

`swift test --filter VaultPreferencesTests` covers persistence format, defaults,
invalid stored values, idle boundaries, and clipboard ownership/expiry decisions.
