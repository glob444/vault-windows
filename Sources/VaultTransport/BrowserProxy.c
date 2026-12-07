#include "VaultTransport.h"
#include <curl/curl.h>
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

typedef struct proxy_client proxy_client;
struct vault_browser_proxy {
    atomic_bool cancelled;
    int listener;
    unsigned short port;
    char *endpoint, *username, *password, *ca, *allowed_hosts, *blocked_hosts;
    pthread_t thread;
    pthread_mutex_t mutex;
    pthread_cond_t drained;
    proxy_client *clients;
    unsigned count;
    bool audit_enabled, audit_overflow;
    size_t audit_length;
    char audit_hosts[16384];
};
struct proxy_client { vault_browser_proxy *proxy; int fd; proxy_client *next; };
static void wipe(void *data, size_t size) { volatile unsigned char *p = data; while (size--) *p++ = 0; }
static pthread_once_t init_once = PTHREAD_ONCE_INIT;
static CURLcode curl_ready;
static void initialize_proxy(void) { curl_ready = curl_global_init(CURL_GLOBAL_DEFAULT); }
static int cancelled(void *context, curl_off_t a, curl_off_t b, curl_off_t c, curl_off_t d) {
    return atomic_load(&((vault_browser_proxy *)context)->cancelled) ? 1 : 0;
}
static bool read_exact(proxy_client *client, unsigned char *data, size_t length) {
    while (length && !atomic_load(&client->proxy->cancelled)) {
        ssize_t n = recv(client->fd, data, length, 0);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return false;
        data += n; length -= n;
    }
    return length == 0;
}
static bool write_exact(proxy_client *client, const unsigned char *data, size_t length) {
    while (length && !atomic_load(&client->proxy->cancelled)) {
        ssize_t n = send(client->fd, data, length, 0);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return false;
        data += n; length -= n;
    }
    return length == 0;
}
static void reply(proxy_client *client, unsigned char status) {
    unsigned char data[] = {5, status, 0, 1, 127, 0, 0, 1, 0, 0};
    write_exact(client, data, sizeof(data));
}
// Canonicalize DNS names without resolving them. Reject empty labels and URL
// syntax so policy matching and libcurl cannot interpret a destination differently.
static bool normalize_host(const char *source, size_t length, char result[254]) {
    if (length && source[length - 1] == '.') length--;
    if (!length || length > 253) return false;
    size_t label = 0;
    for (size_t i = 0; i < length; i++) {
        unsigned char c = source[i];
        if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
        if (c == '.') {
            if (!label || result[i - 1] == '-') return false;
            label = 0;
        } else {
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
            if ((!label && c == '-') || ++label > 63) return false;
        }
        result[i] = c;
    }
    if (!label || result[length - 1] == '-') return false;
    result[length] = 0;
    struct in_addr ipv4;
    return inet_pton(AF_INET, result, &ipv4) != 1;
}
static bool valid_rules(const char *rules) {
    if (!rules || !*rules) return true;
    while (*rules) {
        const char *end = strchr(rules, '\n');
        size_t length = end ? (size_t)(end - rules) : strlen(rules);
        if (length >= 2 && rules[0] == '*' && rules[1] == '.') { rules += 2; length -= 2; }
        char normalized[254];
        if (!normalize_host(rules, length, normalized)) return false;
        if (!end) return true;
        rules = end + 1;
        if (!*rules) return false;
    }
    return true;
}
static bool matches_rules(const char *rule, const char *normalized) {
    size_t host_length = strlen(normalized);
    while (*rule) {
        const char *end = strchr(rule, '\n');
        size_t length = end ? (size_t)(end - rule) : strlen(rule);
        bool wildcard = length >= 2 && rule[0] == '*' && rule[1] == '.';
        if (wildcard) { rule += 2; length -= 2; }
        char suffix[254];
        if (!normalize_host(rule, length, suffix)) return false;
        size_t suffix_length = strlen(suffix);
        if (!wildcard && !strcmp(normalized, suffix)) return true;
        if (wildcard && host_length > suffix_length + 1 &&
            normalized[host_length - suffix_length - 1] == '.' &&
            !strcmp(normalized + host_length - suffix_length, suffix)) return true;
        if (!end) break;
        rule = end + 1;
    }
    return false;
}
static bool host_allowed(vault_browser_proxy *proxy, unsigned char address_type, const char *host) {
    char normalized[254];
    bool named = address_type == 3 && normalize_host(host, strlen(host), normalized);
    // Blocked names lose even on an unrestricted relay. Other destinations keep
    // the relay's usual policy.
    if (named && proxy->blocked_hosts && matches_rules(proxy->blocked_hosts, normalized)) return false;
    if (!proxy->allowed_hosts) return true;
    // An IP address provides no hostname against which to authorize the request.
    return named && matches_rules(proxy->allowed_hosts, normalized);
}
static bool destination(proxy_client *client, char *url, size_t capacity) {
    unsigned char head[4], bytes[256];
    if (!read_exact(client, head, 2) || head[0] != 5 || head[1] == 0) return false;
    unsigned count = head[1];
    if (!read_exact(client, bytes, count)) return false;
    bool anonymous = false;
    for (unsigned i = 0; i < count; i++) if (bytes[i] == 0) anonymous = true;
    unsigned char greeting[] = {5, anonymous ? 0 : 255};
    if (!write_exact(client, greeting, 2) || !anonymous) return false;
    if (!read_exact(client, head, 4) || head[0] != 5 || head[2] != 0) return false;
    if (head[1] != 1) { reply(client, 7); return false; } // CONNECT only; never UDP.
    char host[256] = {0};
    bool ipv6 = false;
    if (head[3] == 3) {
        if (!read_exact(client, bytes, 1) || bytes[0] == 0) return false;
        count = bytes[0];
        if (!read_exact(client, bytes, count)) return false;
        // Reject URL syntax, control bytes and embedded NULs before constructing
        // libcurl's target. The upstream proxy, never local DNS, resolves this.
        for (unsigned i = 0; i < count; i++) {
            unsigned char c = bytes[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                  (c >= '0' && c <= '9') || c == '.' || c == '-')) return false;
        }
        memcpy(host, bytes, count);
    } else if (head[3] == 1 || head[3] == 4) {
        ipv6 = head[3] == 4;
        if (!read_exact(client, bytes, ipv6 ? 16 : 4) ||
            !inet_ntop(ipv6 ? AF_INET6 : AF_INET, bytes, host, sizeof(host))) return false;
    } else { reply(client, 8); return false; }
    if (!read_exact(client, bytes, 2)) return false;
    unsigned port = ((unsigned)bytes[0] << 8) | bytes[1];
    if (!port) return false;
    // Enforce policy before opening an upstream connection or performing DNS.
    if (!host_allowed(client->proxy, head[3], host)) { reply(client, 2); return false; }
    // Opt-in S0 evidence stays in memory and contains only authorized hostnames.
    pthread_mutex_lock(&client->proxy->mutex);
    vault_browser_proxy *proxy = client->proxy;
    if (proxy->audit_enabled) {
        size_t n = strlen(host);
        if (proxy->audit_length + n + 2 <= sizeof(proxy->audit_hosts)) {
            memcpy(proxy->audit_hosts + proxy->audit_length, host, n);
            proxy->audit_length += n;
            proxy->audit_hosts[proxy->audit_length++] = '\n';
            proxy->audit_hosts[proxy->audit_length] = 0;
        } else proxy->audit_overflow = true;
    }
    pthread_mutex_unlock(&proxy->mutex);
    int length = snprintf(url, capacity, ipv6 ? "http://[%s]:%u/" : "http://%s:%u/", host, port);
    return length > 0 && (size_t)length < capacity;
}
static CURL *connect_upstream(proxy_client *client, const char *url) {
    vault_browser_proxy *proxy = client->proxy;
    CURL *curl = curl_easy_init();
    if (!curl) return NULL;
#define OPT(key, value) do { if (curl_easy_setopt(curl, key, value) != CURLE_OK) goto failed; } while (0)
    OPT(CURLOPT_URL, url);
    OPT(CURLOPT_PROTOCOLS_STR, "http");
    OPT(CURLOPT_PROXY, proxy->endpoint);
    OPT(CURLOPT_NOPROXY, "");
    OPT(CURLOPT_PRE_PROXY, "");
    OPT(CURLOPT_PROXYUSERNAME, proxy->username);
    OPT(CURLOPT_PROXYPASSWORD, proxy->password);
    OPT(CURLOPT_PROXYAUTH, (long)CURLAUTH_BASIC);
    OPT(CURLOPT_HTTPPROXYTUNNEL, 1L);
    OPT(CURLOPT_CONNECT_ONLY, 1L);
    OPT(CURLOPT_PROXY_SSL_VERIFYPEER, 1L);
    OPT(CURLOPT_PROXY_SSL_VERIFYHOST, 2L);
    OPT(CURLOPT_NETRC, (long)CURL_NETRC_IGNORED);
    OPT(CURLOPT_NOSIGNAL, 1L);
    OPT(CURLOPT_CONNECTTIMEOUT_MS, 8000L);
    OPT(CURLOPT_TIMEOUT_MS, 10000L);
    OPT(CURLOPT_HTTP_VERSION, (long)CURL_HTTP_VERSION_1_1);
    OPT(CURLOPT_NOPROGRESS, 0L);
    OPT(CURLOPT_XFERINFOFUNCTION, cancelled);
    OPT(CURLOPT_XFERINFODATA, proxy);
    if (proxy->ca) { OPT(CURLOPT_PROXY_CAINFO, proxy->ca); }
    if (curl_easy_perform(curl) != CURLE_OK || atomic_load(&proxy->cancelled)) goto failed;
#undef OPT
    return curl;
failed:
    curl_easy_cleanup(curl); return NULL;
}
static void relay(proxy_client *client, CURL *curl) {
    curl_socket_t upstream;
    if (curl_easy_getinfo(curl, CURLINFO_ACTIVESOCKET, &upstream) != CURLE_OK || upstream == CURL_SOCKET_BAD) return;
    fcntl(client->fd, F_SETFL, fcntl(client->fd, F_GETFL) | O_NONBLOCK);
    unsigned char up[65536], down[65536];
    size_t up_count = 0, down_count = 0;
    bool remote_closed = false;
    while (!atomic_load(&client->proxy->cancelled)) {
        if (up_count) {
            size_t sent = 0; CURLcode code = curl_easy_send(curl, up, up_count, &sent);
            if (code != CURLE_OK && code != CURLE_AGAIN) break;
            if (sent) { up_count -= sent; memmove(up, up + sent, up_count); }
        }
        if (down_count) {
            ssize_t n = send(client->fd, down, down_count, 0);
            if (n > 0) { down_count -= n; memmove(down, down + n, down_count); }
            else if (n == 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR)) break;
        }
        if (!remote_closed && down_count < sizeof(down)) {
            size_t count = 0; CURLcode code = curl_easy_recv(curl, down + down_count, sizeof(down) - down_count, &count);
            if (code != CURLE_OK && code != CURLE_AGAIN) break;
            if (code == CURLE_OK && count == 0) remote_closed = true;
            down_count += count;
        }
        if (remote_closed && down_count == 0) break;
        if (up_count < sizeof(up)) {
            ssize_t n = recv(client->fd, up + up_count, sizeof(up) - up_count, 0);
            if (n > 0) up_count += n;
            else if (n == 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR)) break;
        }
        struct pollfd fds[] = {
            {client->fd, (up_count < sizeof(up) ? POLLIN : 0) | (down_count ? POLLOUT : 0), 0},
            {upstream, (!remote_closed && down_count < sizeof(down) ? POLLIN : 0) | (up_count ? POLLOUT : 0), 0}
        };
        // Check TLS buffered data as well as socket readiness, with bounded
        // cancellation latency. Never decrypt the browser's destination TLS.
        if (poll(fds, 2, 50) < 0 && errno != EINTR) break;
    }
    wipe(up, sizeof(up)); wipe(down, sizeof(down));
}
static void *handle_client(void *context) {
    proxy_client *client = context;
    char url[320];
    if (destination(client, url, sizeof(url))) {
        CURL *curl = connect_upstream(client, url);
        if (curl) { reply(client, 0); relay(client, curl); curl_easy_cleanup(curl); }
        else reply(client, 1);
    }
    vault_browser_proxy *proxy = client->proxy;
    pthread_mutex_lock(&proxy->mutex);
    proxy_client **cursor = &proxy->clients;
    while (*cursor != client) cursor = &(*cursor)->next;
    *cursor = client->next;
    close(client->fd); proxy->count--;
    pthread_cond_broadcast(&proxy->drained);
    pthread_mutex_unlock(&proxy->mutex);
    free(client); return NULL;
}
static void *accept_clients(void *context) {
    vault_browser_proxy *proxy = context;
    while (!atomic_load(&proxy->cancelled)) {
        struct pollfd ready = {proxy->listener, POLLIN, 0};
        if (poll(&ready, 1, 100) <= 0) continue;
        int fd = accept(proxy->listener, NULL, NULL);
        if (fd < 0) continue;
        fcntl(fd, F_SETFD, FD_CLOEXEC);
        int enabled = 1; setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &enabled, sizeof(enabled));
        struct timeval timeout = {10, 0};
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout));
        pthread_mutex_lock(&proxy->mutex);
        proxy_client *client = NULL;
        if (!atomic_load(&proxy->cancelled) && proxy->count < 128) client = calloc(1, sizeof(*client));
        if (!client) { pthread_mutex_unlock(&proxy->mutex); close(fd); continue; }
        client->proxy = proxy; client->fd = fd; client->next = proxy->clients;
        proxy->clients = client; proxy->count++;
        pthread_t thread;
        if (pthread_create(&thread, NULL, handle_client, client) != 0) {
            proxy->clients = client->next; proxy->count--; close(fd); free(client);
        } else pthread_detach(thread);
        pthread_mutex_unlock(&proxy->mutex);
    }
    pthread_mutex_lock(&proxy->mutex);
    if (proxy->listener >= 0) { close(proxy->listener); proxy->listener = -1; }
    pthread_mutex_unlock(&proxy->mutex);
    return NULL;
}
static void erase(char *value) { if (value) { wipe(value, strlen(value)); free(value); } }
vault_browser_proxy *vault_browser_proxy_create(const char *endpoint, const char *username, const char *password, const char *ca) {
    if (!endpoint || !*endpoint) return NULL;
    return vault_browser_proxy_create_with_host_rules(endpoint, username, password, ca, NULL, NULL);
}
vault_browser_proxy *vault_browser_proxy_create_with_allowed_hosts(const char *endpoint, const char *username,
    const char *password, const char *ca, const char *allowed_hosts) {
    return vault_browser_proxy_create_with_host_rules(endpoint, username, password, ca, allowed_hosts, NULL);
}
vault_browser_proxy *vault_browser_proxy_create_with_host_rules(const char *endpoint, const char *username,
    const char *password, const char *ca, const char *allowed_hosts, const char *blocked_hosts) {
    // An empty block list would read as "nothing blocked"; callers pass NULL for that.
    if (!valid_rules(allowed_hosts) || (blocked_hosts && (!*blocked_hosts || !valid_rules(blocked_hosts)))) return NULL;
    pthread_once(&init_once, initialize_proxy);
    if (curl_ready != CURLE_OK || !endpoint || (!*endpoint && !allowed_hosts) ||
        (*endpoint && strncmp(endpoint, "http://", 7) && strncmp(endpoint, "https://", 8) && strncmp(endpoint, "socks5h://", 10))) return NULL;
    vault_browser_proxy *proxy = calloc(1, sizeof(*proxy));
    if (!proxy) return NULL;
    proxy->listener = -1; atomic_init(&proxy->cancelled, false);
    pthread_mutex_init(&proxy->mutex, NULL); pthread_cond_init(&proxy->drained, NULL);
    proxy->endpoint = strdup(endpoint); proxy->username = strdup(username ?: ""); proxy->password = strdup(password ?: "");
    proxy->ca = ca ? strdup(ca) : NULL;
    proxy->allowed_hosts = allowed_hosts ? strdup(allowed_hosts) : NULL;
    proxy->blocked_hosts = blocked_hosts ? strdup(blocked_hosts) : NULL;
    if (!proxy->endpoint || !proxy->username || !proxy->password || (ca && !proxy->ca) ||
        (allowed_hosts && !proxy->allowed_hosts) || (blocked_hosts && !proxy->blocked_hosts)) goto failed;
    proxy->listener = socket(AF_INET, SOCK_STREAM, 0);
    if (proxy->listener < 0) goto failed;
    fcntl(proxy->listener, F_SETFD, FD_CLOEXEC);
    struct sockaddr_in address = {.sin_len = sizeof(address), .sin_family = AF_INET, .sin_port = 0, .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    if (bind(proxy->listener, (struct sockaddr *)&address, sizeof(address)) != 0 || listen(proxy->listener, 64) != 0) goto failed;
    socklen_t size = sizeof(address);
    if (getsockname(proxy->listener, (struct sockaddr *)&address, &size) != 0) goto failed;
    proxy->port = ntohs(address.sin_port);
    if (pthread_create(&proxy->thread, NULL, accept_clients, proxy) != 0) goto failed;
    return proxy;
failed:
    if (proxy->listener >= 0) close(proxy->listener);
    erase(proxy->endpoint); erase(proxy->username); erase(proxy->password); erase(proxy->ca); erase(proxy->allowed_hosts); erase(proxy->blocked_hosts);
    pthread_mutex_destroy(&proxy->mutex); pthread_cond_destroy(&proxy->drained); free(proxy); return NULL;
}
unsigned short vault_browser_proxy_port(vault_browser_proxy *proxy) { return proxy->port; }
void vault_browser_proxy_enable_destination_audit(vault_browser_proxy *proxy) {
    pthread_mutex_lock(&proxy->mutex); proxy->audit_enabled = true; pthread_mutex_unlock(&proxy->mutex);
}
int vault_browser_proxy_copy_destinations(vault_browser_proxy *proxy, char *buffer, size_t capacity) {
    pthread_mutex_lock(&proxy->mutex);
    int result = -1;
    if (proxy->audit_enabled && !proxy->audit_overflow && capacity > proxy->audit_length) {
        memcpy(buffer, proxy->audit_hosts, proxy->audit_length + 1);
        result = (int)proxy->audit_length;
    }
    pthread_mutex_unlock(&proxy->mutex);
    return result;
}

void vault_browser_proxy_cancel(vault_browser_proxy *proxy) {
    atomic_store(&proxy->cancelled, true);
    pthread_mutex_lock(&proxy->mutex);
    if (proxy->listener >= 0) shutdown(proxy->listener, SHUT_RDWR);
    for (proxy_client *client = proxy->clients; client; client = client->next) shutdown(client->fd, SHUT_RDWR);
    pthread_mutex_unlock(&proxy->mutex);
}
void vault_browser_proxy_free(vault_browser_proxy *proxy) {
    if (!proxy) return;
    vault_browser_proxy_cancel(proxy); pthread_join(proxy->thread, NULL);
    pthread_mutex_lock(&proxy->mutex);
    while (proxy->count) pthread_cond_wait(&proxy->drained, &proxy->mutex);
    pthread_mutex_unlock(&proxy->mutex);
    if (proxy->listener >= 0) close(proxy->listener);
    erase(proxy->endpoint); erase(proxy->username); erase(proxy->password); erase(proxy->ca); erase(proxy->allowed_hosts); erase(proxy->blocked_hosts);
    pthread_mutex_destroy(&proxy->mutex); pthread_cond_destroy(&proxy->drained); free(proxy);
}
