"""Local-only proxy/TLS fixture. Never opens an outbound connection."""
import gzip
import base64
import json
import os
from pathlib import Path
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import parse_qs, urlsplit

root = Path(sys.argv[1])
root.mkdir(exist_ok=True)
config = root / "certificate.cnf"
config.write_text("""[req]
distinguished_name=dn
x509_extensions=ext
prompt=no
[dn]
CN=vault-proxy-test.invalid
[ext]
subjectAltName=DNS:vault-proxy-test.invalid,DNS:api.steampowered.com,DNS:steamcommunity.com,IP:127.0.0.1,IP:::1
basicConstraints=critical,CA:TRUE
keyUsage=critical,digitalSignature,keyEncipherment,keyCertSign
""")
cert, key = root / "cert.pem", root / "key.pem"

def find_openssl():
    """The system OpenSSL. On Windows: the one on PATH, else the one that Git for Windows ships."""
    if os.name != "nt":
        return "/usr/bin/openssl"
    import shutil
    candidates = [shutil.which("openssl")]
    git_roots = []
    try:
        # "<Git>/mingw64/libexec/git-core" -> "<Git>"
        exec_path = subprocess.run(["git", "--exec-path"], capture_output=True, text=True, check=True).stdout.strip()
        if exec_path:
            git_roots.append(Path(exec_path).parents[2])
    except (OSError, subprocess.CalledProcessError, IndexError):
        pass
    for variable in ("ProgramFiles", "ProgramW6432", "ProgramFiles(x86)", "LocalAppData"):
        folder = os.environ.get(variable)
        if folder:
            git_roots.append(Path(folder) / ("Programs/Git" if variable == "LocalAppData" else "Git"))
    for git_root in git_roots:
        candidates += [git_root / "usr" / "bin" / "openssl.exe", git_root / "mingw64" / "bin" / "openssl.exe"]
    for candidate in candidates:
        if candidate and os.path.isfile(candidate):
            return str(candidate)
    sys.exit("proxy_server.py: openssl.exe was not found. Install Git for Windows, or put OpenSSL on PATH.")

subprocess.run([find_openssl(), "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-config", str(config), "-keyout", str(key), "-out", str(cert)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(cert, key)
log_lock = threading.Lock()

def log(event, **values):
    with log_lock:
        with (root / "events.jsonl").open("a") as f:
            f.write(json.dumps(dict(event=event, **values)) + "\n")

def read_exact(sock, count):
    result = b""
    while len(result) < count:
        part = sock.recv(count - len(result))
        if not part:
            raise EOFError()
        result += part
    return result

def read_headers(sock):
    result = b""
    while not result.endswith(b"\r\n\r\n"):
        result += read_exact(sock, 1)
        if len(result) > 65536:
            raise ValueError()
    return result.decode("latin1")

class TunnelTLS:
    """TLS over either TCP or the proxy's TLS stream, without outbound I/O."""
    def __init__(self, sock, initial=b""):
        self.sock = sock
        self.incoming, self.outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
        self.tls = context.wrap_bio(self.incoming, self.outgoing, server_side=True)
        if initial:
            self.incoming.write(initial)
        self.perform(self.tls.do_handshake)
    def flush(self):
        while self.outgoing.pending:
            self.sock.sendall(self.outgoing.read())
    def perform(self, operation):
        while True:
            try:
                result = operation()
                self.flush()
                return result
            except ssl.SSLWantReadError:
                self.flush()
                data = self.sock.recv(65536)
                if not data:
                    raise EOFError()
                self.incoming.write(data)
            except ssl.SSLWantWriteError:
                self.flush()
    def recv(self, count):
        return self.perform(lambda: self.tls.read(count))
    def sendall(self, data):
        while data:
            count = self.perform(lambda: self.tls.write(data))
            data = data[count:]
    def __enter__(self):
        return self
    def __exit__(self, *args):
        self.sock.close()

def serve_tls(sock, initial=b""):
    with TunnelTLS(sock, initial) as tls:
        headers = read_headers(tls)
        request = headers.split("\r\n")[0]
        log("request", request=request, headers=headers)
        request_body = b""
        for line in headers.split("\r\n"):
            if line.lower().startswith("content-length:"):
                request_body = read_exact(tls, int(line.split(":", 1)[1].strip()))
        path = request.split()[1]
        if path.startswith("/byte-echo"):
            body = request_body or b"fixture-byte-body"
            tls.sendall(b"HTTP/1.1 100 Continue\r\nSet-Cookie: interim=discard\r\n\r\n"
                        b"HTTP/1.1 200 OK\r\nSet-Cookie: browserid=fixture-browser; Path=/\r\n"
                        b"Set-Cookie: steamCountry=fixture-country; Path=/\r\n"
                        b"Content-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
            return
        if path == "/headers-over-limit":
            tls.sendall(b"HTTP/1.1 200 OK\r\n" + b"X-Padding: " + b"x" * (128 * 1024) + b"\r\nContent-Length: 0\r\n\r\n")
            return
        if path == "/slow":
            time.sleep(2)
        if path == "/drop":
            return
        if path == "/redirect":
            tls.sendall(("HTTP/1.1 302 Found\r\nLocation: https://127.0.0.1:%d/leak\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" % ports["direct"]).encode())
            return
        if path == "/geo-down":
            tls.sendall(b"HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            return
        if path == "/geo":
            body = b'{"ip":"203.0.113.9","country":"DE","timezone":"Europe/Berlin"}'
            tls.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
            return
        if path in ("/gzip", "/gzip-over-limit"):
            plain = b'{"success":true,"compressed":true}' if path == "/gzip" else b"x" * (8 * 1024 * 1024 + 1)
            body = gzip.compress(plain)
            tls.sendall(b"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
            return
        if "GenerateAccessToken" in path:
            log("fixture_form", body=request_body.decode("ascii"))
            mode = parse_qs(request_body.decode("ascii")).get("refresh_token", [""])[0]
            cases = {
                "fixture-empty": b'{"response":{"access_token":""}}',
                "fixture-missing": b'{"response":{}}',
                "fixture-null": b'{"response":{"access_token":null}}',
                "fixture-wrong-type": b'{"response":{"access_token":123}}',
                "fixture-duplicate": b'{"response":{"access_token":"first","access_token":"second"}}',
                "fixture-malformed": b'{bad-fixture-json',
                "fixture-control": b'{"response":{"access_token":"bad\\nvalue"}}',
                "fixture-error": b'{"message":"FIXTURE_SECRET_CANARY","response":{}}',
                "fixture-oversized": b'{"response":{"access_token":"' + b'x' * (128 * 1024) + b'"}}',
            }
            if mode == "fixture-http":
                tls.sendall(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                return
            body = cases.get(mode, b'{"response":{"access_token":"fixture-access"}}')
        elif "detailspage" in path:
            body = b'<div class="mobileconf_details">Fixture trade</div>'
        elif "/mobileconf/" in path:
            params = parse_qs(urlsplit(path).query or request_body.decode("ascii"))
            mode = params.get("p", [""])[0]
            if request_body:
                log("fixture_form", body=request_body.decode("ascii"))
            if mode == "fixture-login":
                tls.sendall(b"HTTP/1.1 302 Found\r\nLocation: https://steamcommunity.com/login/home?secret=FIXTURE_SECRET_CANARY\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                return
            if mode == "fixture-forbidden":
                tls.sendall(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                return
            if mode == "fixture-needauth":
                body = b'{"needauth":true}'
            elif mode == "fixture-error":
                body = b'{"success":false,"message":"FIXTURE_SECRET_CANARY"}'
            elif mode == "fixture-malformed":
                body = b'{"success":"FIXTURE_SECRET_CANARY"}'
            elif mode == "fixture-list" and "getlist" in path:
                body = b'{"success":true,"conf":[{"id":"123","nonce":"456","creator_id":"789","type":2},{"id":124,"nonce":18446744073709551615,"creator_id":790,"type":"2"}]}'
            else:
                body = b'{"success":true,"conf":[]}'
        elif "QueryTime" in path:
            body = json.dumps({"response": {"server_time": str(int(time.time()))}}).encode()
        elif "detailspage" in path:
            body = b'<div class="mobileconf_details">Fixture trade</div>'
        else:
            body = b'{"success":true,"conf":[]}'
        tls.sendall(b"HTTP/1.1 200 OK\r\nx-eresult: 1\r\nContent-Type: application/json\r\nContent-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)

def serve_destination(sock):
    first = read_exact(sock, 1)
    if first == b"\x16":
        return serve_tls(sock, first)
    headers = first.decode("latin1") + read_headers(sock)
    log("browser_request", request=headers.split("\r\n")[0], headers=headers)
    body = ('''<!doctype html><title>Vault proxy fixture</title><h1>PROXY_PAGE_OK</h1><script>
    fetch('/asset').then(r=>r.text()).then(()=>document.body.dataset.resource='ok');
    const rtc = new RTCPeerConnection({iceServers:[{urls:'stun:127.0.0.1:%d'}]});
    let candidates=0; rtc.onicecandidate=e=>{if(e.candidate)candidates++;};
    rtc.createDataChannel('fixture');rtc.createOffer().then(d=>rtc.setLocalDescription(d));
    setTimeout(()=>{rtc.close();fetch('/complete?resource='+document.body.dataset.resource+'&candidates='+candidates);},1000);
    </script>''' % ports['stun']).encode()
    sock.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)

def handle(sock, kind):
    sock.settimeout(5)
    try:
        if kind in ("direct", "direct6"):
            log("DIRECT_LEAK")
            return
        if kind == "bridge":
            read_headers(sock)
            body = b'<h1>BRIDGE_OK</h1>'
            log("bridge_request")
            sock.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
            return
        if kind == "https":
            sock = context.wrap_socket(sock, server_side=True)
        if kind in ("http", "auth", "reject", "https"):
            headers = read_headers(sock)
            log("connect", kind=kind, target=headers.split("\r\n")[0], headers=headers)
            if kind == "reject":
                sock.sendall(b"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n")
                return
            expected = "Proxy-Authorization: Basic " + base64.b64encode(b"fixture-user:fixture-password").decode()
            if kind == "auth" and expected.lower() not in headers.lower():
                sock.sendall(b'HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm="fixture"\r\nContent-Length: 0\r\n\r\n')
                return
            sock.sendall(b"HTTP/1.1 200 Connection established\r\n\r\n")
        else:
            version, count = read_exact(sock, 2)
            read_exact(sock, count)
            if kind == "socks_auth":
                sock.sendall(b"\x05\x02")
                _, count = read_exact(sock, 2)
                username = read_exact(sock, count)
                count = read_exact(sock, 1)[0]
                password = read_exact(sock, count)
                accepted = username == b"fixture-user" and password == b"fixture-password"
                sock.sendall(b"\x01\x00" if accepted else b"\x01\x01")
                if not accepted:
                    log("auth_rejected"); return
            else:
                sock.sendall(b"\x05\x00")
            version, command, reserved, atyp = read_exact(sock, 4)
            if atyp == 3:
                host = read_exact(sock, read_exact(sock, 1)[0]).decode()
            elif atyp == 1:
                host = socket.inet_ntop(socket.AF_INET, read_exact(sock, 4))
            else:
                host = socket.inet_ntop(socket.AF_INET6, read_exact(sock, 16))
            port = int.from_bytes(read_exact(sock, 2), "big")
            log("socks", kind=kind, host=host, port=port, address_type=atyp)
            sock.sendall(b"\x05\x00\x00\x01\x7f\x00\x00\x01\x01\xbb")
        serve_destination(sock)
    except (OSError, EOFError, ValueError):
        pass
    finally:
        sock.close()

def listen(kind):
    listener = socket.socket(socket.AF_INET6 if kind == "direct6" else socket.AF_INET)
    listener.bind(("::1" if kind == "direct6" else "127.0.0.1", 0))
    listener.listen()
    port = listener.getsockname()[1]
    def loop():
        while True:
            sock, _ = listener.accept()
            threading.Thread(target=handle, args=(sock, kind), daemon=True).start()
    threading.Thread(target=loop, daemon=True).start()
    return port

ports = {kind: listen(kind) for kind in ["http", "auth", "reject", "https", "socks", "socks_auth", "direct", "direct6", "bridge"]}
stun = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
stun.bind(('127.0.0.1', 0))
ports['stun'] = stun.getsockname()[1]
def observe_udp():
    while True:
        stun.recvfrom(65536)
        log('UDP_LEAK')
threading.Thread(target=observe_udp, daemon=True).start()
print(json.dumps(dict(ports=ports, certificate=str(cert))), flush=True)
sys.stdin.read()
