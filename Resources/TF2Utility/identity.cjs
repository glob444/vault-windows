'use strict';
// What a login tells Steam about "this computer". Each account gets its own
// stable pair, so nothing here is shared between accounts or taken from this Mac.
const { createHash } = require('node:crypto');
const NAME_CHARS = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789';
function deviceIdentity(steamID) {
  const hash = createHash('sha256').update(`vault-device:${steamID}`).digest();
  let machineName = 'DESKTOP-';
  for (let i = 0; i < 7; i++) machineName += NAME_CHARS[hash[i] % NAME_CHARS.length];
  // Sent where a Steam client sends its LAN address. Steam replaces an older
  // session only when account, public IP and this value all match, so it stays
  // out of the common home ranges a real Steam client on the account would use.
  const logonID = `10.${1 + hash[8] % 254}.${hash[9]}.${2 + hash[10] % 253}`;
  // 20 = Windows 11, the system the sign-in step already reports for this name.
  return { machineName, logonID, clientOS: 20 };
}
module.exports = { deviceIdentity };
