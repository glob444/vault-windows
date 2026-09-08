#include "VaultTransport.h"
#include <curl/curl.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>
#include <pthread.h>

typedef struct { char *bytes; size_t size; size_t capacity; size_t limit; } buffer;
struct vault_transfer { atomic_bool cancelled; buffer body; buffer headers; long status; };
static pthread_once_t once = PTHREAD_ONCE_INIT;
static CURLcode initialization;
static void initialize(void) { initialization = curl_global_init(CURL_GLOBAL_DEFAULT); }
static void wipe(void *pointer, size_t size) {
    volatile unsigned char *bytes = pointer;
    while (size--) *bytes++ = 0;
}
static size_t receive(char *data, size_t size, size_t count, void *context) {
    buffer *b = context;
    if (size && count > SIZE_MAX / size) return 0;
    size_t length = size * count;
    if (length > b->limit - b->size) return 0;
    size_t needed = b->size + length + 1;
    if (needed > b->capacity) {
        size_t capacity = b->capacity ? b->capacity * 2 : 4096;
        if (capacity < needed) capacity = needed;
        if (capacity > b->limit + 1) capacity = b->limit + 1;
        char *bytes = malloc(capacity);
        if (!bytes) return 0;
        if (b->bytes) {
            memcpy(bytes, b->bytes, b->size);
            wipe(b->bytes, b->capacity); free(b->bytes);
        }
        b->bytes = bytes; b->capacity = capacity;
    }
    memcpy(b->bytes + b->size, data, length); b->size += length;
    b->bytes[b->size] = 0;
    return length;
}
static int progress(void *context, curl_off_t a, curl_off_t b, curl_off_t c, curl_off_t d) {
    return atomic_load(&((vault_transfer *)context)->cancelled) ? 1 : 0;
}
vault_transfer *vault_transfer_create(void) {
    vault_transfer *t = calloc(1, sizeof(*t));
    if (t) { atomic_init(&t->cancelled, 0); t->body.limit = 8 * 1024 * 1024; t->headers.limit = 128 * 1024; }
    return t;
}
void vault_transfer_cancel(vault_transfer *t) { atomic_store(&t->cancelled, 1); }
void vault_transfer_free(vault_transfer *t) {
    if (!t) return;
    if (t->body.bytes) { wipe(t->body.bytes, t->body.capacity); free(t->body.bytes); }
    if (t->headers.bytes) { wipe(t->headers.bytes, t->headers.capacity); free(t->headers.bytes); }
    free(t);
}
int vault_transfer_send(vault_transfer *t, const char *url, const char *method,
    const char *headers, const void *body, size_t body_size, const char *proxy,
    const char *username, const char *password, long timeout_ms, const char *certificate_authority) {
    pthread_once(&once, initialize);
    if (initialization != CURLE_OK) return initialization;
    if (atomic_load(&t->cancelled)) return CURLE_ABORTED_BY_CALLBACK;
    // Defense in depth: callers cannot request a locally resolved SOCKS variant.
    if (!proxy || (*proxy && strncmp(proxy, "http://", 7) && strncmp(proxy, "https://", 8) && strncmp(proxy, "socks5h://", 10))) return CURLE_BAD_FUNCTION_ARGUMENT;
    CURL *curl = curl_easy_init();
    if (!curl) return CURLE_FAILED_INIT;
    CURLcode result = CURLE_OK;
    struct curl_slist *list = NULL;
    size_t header_size = strlen(headers);
    char *copy = strdup(headers), *cursor = NULL;
    if (!copy) { curl_easy_cleanup(curl); return CURLE_OUT_OF_MEMORY; }
    for (char *line = strtok_r(copy, "\n", &cursor); line; line = strtok_r(NULL, "\n", &cursor)) {
        struct curl_slist *next = curl_slist_append(list, line);
        if (!next) { result = CURLE_OUT_OF_MEMORY; goto cleanup; }
        list = next;
    }
#define SET(option, value) do { result = curl_easy_setopt(curl, option, value); if (result != CURLE_OK) goto cleanup; } while (0)
    SET(CURLOPT_URL, url);
    SET(CURLOPT_PROTOCOLS_STR, "https");
    SET(CURLOPT_REDIR_PROTOCOLS_STR, "https");
    SET(CURLOPT_FOLLOWLOCATION, 0L);
    SET(CURLOPT_MAXREDIRS, 0L);
    SET(CURLOPT_PROXY, proxy);
    SET(CURLOPT_NOPROXY, ""); // Overrides NO_PROXY, including localhost and wildcard bypasses.
    SET(CURLOPT_PRE_PROXY, "");
    SET(CURLOPT_PROXYUSERNAME, username);
    SET(CURLOPT_PROXYPASSWORD, password);
    SET(CURLOPT_PROXYAUTH, (long)CURLAUTH_BASIC);
    SET(CURLOPT_HTTPPROXYTUNNEL, 1L); // The proxy resolves the HTTPS destination.
    SET(CURLOPT_SSL_VERIFYPEER, 1L);
    SET(CURLOPT_SSL_VERIFYHOST, 2L);
    SET(CURLOPT_PROXY_SSL_VERIFYPEER, 1L);
    SET(CURLOPT_PROXY_SSL_VERIFYHOST, 2L);
    SET(CURLOPT_NETRC, (long)CURL_NETRC_IGNORED);
    SET(CURLOPT_NOSIGNAL, 1L);
    SET(CURLOPT_TIMEOUT_MS, timeout_ms);
    SET(CURLOPT_CONNECTTIMEOUT_MS, timeout_ms < 8000 ? timeout_ms : 8000L);
    SET(CURLOPT_HTTP_VERSION, (long)CURL_HTTP_VERSION_1_1); // No QUIC/UDP path.
    SET(CURLOPT_FRESH_CONNECT, 1L);
    SET(CURLOPT_FORBID_REUSE, 1L);
    SET(CURLOPT_ACCEPT_ENCODING, ""); // Decode supported HTTP compression in the bounded body callback.
    SET(CURLOPT_HTTPHEADER, list);
    SET(CURLOPT_HEADEROPT, (long)CURLHEADER_SEPARATE);
    if (certificate_authority) {
        SET(CURLOPT_CAINFO, certificate_authority);
        SET(CURLOPT_PROXY_CAINFO, certificate_authority);
    }
    if (body) {
        SET(CURLOPT_POSTFIELDSIZE_LARGE, (curl_off_t)body_size);
        SET(CURLOPT_POSTFIELDS, body);
    }
    SET(CURLOPT_CUSTOMREQUEST, method);
    SET(CURLOPT_WRITEFUNCTION, receive);
    SET(CURLOPT_WRITEDATA, &t->body);
    SET(CURLOPT_HEADERFUNCTION, receive);
    SET(CURLOPT_HEADERDATA, &t->headers);
    SET(CURLOPT_NOPROGRESS, 0L);
    SET(CURLOPT_XFERINFOFUNCTION, progress);
    SET(CURLOPT_XFERINFODATA, t);
    result = curl_easy_perform(curl);
    if (result == CURLE_OK) result = curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &t->status);
cleanup:
    curl_easy_cleanup(curl);
    for (struct curl_slist *item = list; item; item = item->next) wipe(item->data, strlen(item->data));
    curl_slist_free_all(list); wipe(copy, header_size); free(copy);
    return result;
}
const void *vault_transfer_body(vault_transfer *t, size_t *size) { *size = t->body.size; return t->body.bytes; }
const void *vault_transfer_headers(vault_transfer *t, size_t *size) { *size = t->headers.size; return t->headers.bytes; }
long vault_transfer_status(vault_transfer *t) { return t->status; }
