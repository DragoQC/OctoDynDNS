# OctoDynDNS architecture

One .NET 10 ASP.NET Core process owns the admin UI, status endpoints and scheduled worker. C# keeps scheduling, HTTP, JSON, validation and interactive components in the same runtime. The workload is dominated by waiting for network requests and the next check.

```text
Blazor settings ─── test ──────────────► DnsUpdater (preview)
        │
        └── save ──► DnsWorker ◄──────► StateStore
                        │
                    start / save / timer
                        ▼
                    DnsUpdater ──► IpLookup ──► public HTTPS or router JSON
                        │
                        └────────► IDnsProvider ──► read, compare, conditional edit
```

## One check across multiple entries

1. `Settings.Prepare` takes a snapshot and validates the protocol, DNS names, URLs, credentials, TLS pin and interval. Each entry is a complete name, normalized to lowercase with one optional trailing dot removed. Duplicate names and misplaced wildcards are rejected. Blank saved credential fields can be reused only for the same API and endpoint. Router credentials also require the same source, authentication method and pin.
2. `IpLookup` queries only the selected source. The default fetches plain text from an IPv4 lookup service. Router JSON supports dotted field names, array indexes and a `wan-health` selector. It requires a canonical public IPv4 string. Source failure stops the check before contacting DNS.
3. `DnsUpdater` selects one `IDnsProvider` and shares the detected IP across the list. For the record APIs, `ZoneResolver` tries the longest possible zone first, removing one label only on a confirmed empty result. It omits a leading `*.` from zone discovery and keeps it for the exact record lookup. Positive and negative zone lookups are cached for this cycle. Errors, disabled access and ambiguous results stop resolution for that name. No public suffix list is needed.
4. Each record API requires one A record with the expected full name, valid IPv4 content and a usable ID. It edits only `content` in the resolved zone to preserve TTL and metadata. Missing and duplicate records fail independently. The service never requests record creation or deletion.
5. The result per name is `Unchanged`, `WouldUpdate`, `Updated` or `Failed`. A write requires both a saved configuration with automatic updates enabled and a worker check. The UI preview and `--check` always bypass writes. A successful edit means the provider accepted it; external caches can still hold the previous IP.

### Protocol boundaries

| Adapter | Read | Write and verification |
| --- | --- | --- |
| `JsonV3` | `GET /domain/listAll?domain={candidate}` with exact filtering and `X-API-Key` / `X-Secret-API-Key`; `GET /dns/retrieveByNameType/{domain}/A/{relative-name}` with an empty final segment for the apex | `POST /dns/edit/{domain}/{id}`. Require `status: SUCCESS`; surface a warning for provider advisories. |
| `RestV4` | `GET /zones?name={candidate}`, then `GET /zones/{zone}/dns_records?type=A&name={hostname}&per_page=2` | `PATCH /zones/{zone}/dns_records/{id}`. Require `success`, the matching ID and content. |
| `DynDns2` | OS resolver in monitor-only mode, or a separate provider lookup API described below | Only with a verified API lookup: authenticated GET with hostname and IPv4. Accept only `good IP` or `nochg IP`. |

Outbound DynDNS2 refuses wildcard names. Its optional lookup is a provider-specific extension: `GET {recordUrl}?type=A&name={fullName}` must return e.g. `{"status":"SUCCESS","records":[{"name":"home.example.org","type":"A","content":"1.1.1.1"}]}`. Both paths use Basic authentication. Missing, multiple or mismatched results block edits. Old configurations without the extension load in monitor mode. Before submitting, the adapter stores a 30-minute deadline per hostname with the endpoint in `receipts.json`. An unsuccessful or uncertain attempt suppresses more submissions for that target until the deadline, while scheduled checks continue. A confirmed address allows a different new address through immediately. Every adapter rereads the record on the next check.

## Scheduling and trust

- `DnsWorker` serializes saves and scheduled checks. It checks at startup when configured, on save, and after each interval measured from completion. A failed check normally retries at the next interval. Read-only previews use a separate snapshot and never replace the running status.
- Source and DNS requests have separate clients, HTTPS, disabled redirects and cookies, a 1 MiB response limit, 15-second HTTP timeouts and a 45-second budget per DNS name. Names are processed sequentially, so slow requests can extend the interval. Only a router can use a configured SHA-256 leaf pin in place of normal chain and hostname validation. No fallback silently changes the source.
- `StateStore` writes a same-directory temporary file, then replaces the previous file. Credential fields and raw response messages stay out of status and logs. The worker records the stage, time, old and desired IP, HTTP status and safe provider codes. It retains ten results and the last successful check per name. Removing an entry, switching providers or restarting clears the corresponding history.
- Blazor runs on the server. JavaScript persists only language and theme. Loopback, host and origin checks, antiforgery middleware and frame denial protect the local interface. The container and its local accounts are trusted; there is no multi-user authentication or public administration API.
- The service manages one provider and one IPv4 source for all entries. Round-robin record sets, IPv6, automatic router discovery, public exposure and container provisioning are outside this version.
