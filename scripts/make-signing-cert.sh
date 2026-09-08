#!/bin/zsh
# Creates a local self-signed "Vault Dev" code signing certificate in your
# login keychain so Vault keeps the same designated requirement across rebuilds.
# macOS still uses a per-build Keychain partition for self-signed code, so this
# alone does not eliminate password prompts. Use an Apple-issued identity for that.
# Run it yourself once:  ./scripts/make-signing-cert.sh
set -e
if security find-identity -v -p codesigning 2>/dev/null | grep -q "Vault Dev"; then
  echo "Vault Dev certificate already exists."; exit 0
fi
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT; cd "$T"
cat > ext.cnf <<'CNF'
[req]
distinguished_name=dn
x509_extensions=v3
prompt=no
[dn]
CN=Vault Dev
[v3]
basicConstraints=critical,CA:false
keyUsage=critical,digitalSignature
extendedKeyUsage=critical,codeSigning
subjectKeyIdentifier=hash
CNF
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -keyout key.pem -out cert.pem -config ext.cnf 2>/dev/null
P=$(openssl rand -hex 16)
openssl pkcs12 -export -inkey key.pem -in cert.pem -name "Vault Dev" -out vaultdev.p12 -passout "pass:$P" -legacy 2>/dev/null \
  || openssl pkcs12 -export -inkey key.pem -in cert.pem -name "Vault Dev" -out vaultdev.p12 -passout "pass:$P"
KC=~/Library/Keychains/login.keychain-db
security import vaultdev.p12 -k "$KC" -P "$P" -T /usr/bin/codesign -T /usr/bin/security -A
# Trust it for code signing (user-level trust; macOS may ask for your password once).
security add-trusted-cert -r trustRoot -p codeSign -k "$KC" cert.pem
security find-identity -v -p codesigning | grep "Vault Dev" && echo "Done. Now rebuild with ./scripts/build-app.sh"
