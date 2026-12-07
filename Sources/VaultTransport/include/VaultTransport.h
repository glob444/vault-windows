#include <stddef.h>
typedef struct vault_transfer vault_transfer;
vault_transfer *vault_transfer_create(void);
void vault_transfer_cancel(vault_transfer *transfer);
void vault_transfer_free(vault_transfer *transfer);
// proxy is either an explicit endpoint or "" for an explicitly direct route.
// All credentials and responses remain in memory. No redirect or direct retry.
int vault_transfer_send(vault_transfer *transfer, const char *url, const char *method,
    const char *headers, const void *body, size_t body_size, const char *proxy,
    const char *username, const char *password, long timeout_ms, const char *certificate_authority);
const void *vault_transfer_body(vault_transfer *transfer, size_t *size);
const void *vault_transfer_headers(vault_transfer *transfer, size_t *size);
long vault_transfer_status(vault_transfer *transfer);

// Account-scoped loopback SOCKS5 relay. Upstream credentials remain in memory.
typedef struct vault_browser_proxy vault_browser_proxy;
vault_browser_proxy *vault_browser_proxy_create(const char *proxy, const char *username,
    const char *password, const char *certificate_authority);
// Newline-separated DNS rules: exact host or *.domain. NULL is unrestricted;
// an empty string denies all. Invalid rules fail creation. Rules are copied.
vault_browser_proxy *vault_browser_proxy_create_with_allowed_hosts(const char *proxy, const char *username,
    const char *password, const char *certificate_authority, const char *allowed_hosts);
// blocked_hosts uses the same rule syntax and wins over allowed_hosts, also on
// an unrestricted relay. NULL blocks nothing; an empty string fails creation.
vault_browser_proxy *vault_browser_proxy_create_with_host_rules(const char *proxy, const char *username,
    const char *password, const char *certificate_authority, const char *allowed_hosts, const char *blocked_hosts);
unsigned short vault_browser_proxy_port(vault_browser_proxy *proxy);
/* Opt-in, bounded in-memory S0 host audit. Copy returns -1 if unavailable/full. */
void vault_browser_proxy_enable_destination_audit(vault_browser_proxy *proxy);
int vault_browser_proxy_copy_destinations(vault_browser_proxy *proxy, char *buffer, size_t capacity);
void vault_browser_proxy_cancel(vault_browser_proxy *proxy);
void vault_browser_proxy_free(vault_browser_proxy *proxy);
