# OctoDynDNS

Keep multiple DNS **A records** pointed at one public IPv4 address. Configure one DNS provider, then add full names across any zones the credentials can manage. Each entry has its own check result and recent history. The default checks every five minutes with DNS writes **off**.

The app is one ASP.NET Core process with a Blazor Server settings page. The worker continues running when you close the browser. No database, Node installation, CDN or router integration is required.

## Run locally

With the .NET 10 SDK and ASP.NET Core 10 runtime:

```bash
dotnet run --project src/DynamicDns
```

Open **[http://127.0.0.1:5080](http://127.0.0.1:5080)**. A fresh installation waits for configuration. The page supports English, French, and light and dark themes.

## Configure DNS

1. Create an A record for each name at your authoritative provider. Use a short TTL if supported (e.g. 600 seconds). Enable API access for each zone and scope the credentials to zone discovery and DNS read/write on those zones.
2. Under **DNS provider**, choose the API format from the provider's documentation. Enter the HTTPS URL and credentials separately. URLs must omit credentials, query strings and fragments.
3. In **DNS entries**, add full names one at a time, for example `example.org`, `*.example.org`, `home.example.org` and `example.net`. A wildcard is a separate, literal record. It never selects or edits all the subdomains.
4. Choose **IP detection**. Use **Test** on one row or **Test setup** for the list. Check the detected address and each result before saving. Saving with **Automatic updates** off starts scheduled read-only checks.
5. Turn **Automatic updates** on and **Save settings** to update changed records immediately and on schedule. To pause writes, switch it off and save again. Removing a row and saving only stops monitoring that name. You can save an empty list to stop all checks.

### Reading the results

Each row shows the latest UTC check, the DNS address and proposed change when available, and the step that failed. For example, `DNS update · HTTP 403 · INSUFFICIENT_SCOPE` means the record was read but the credential could not edit it. `API_ACCESS_DISABLED` means the domain needs API access enabled. Check the zone permissions and name if no matching zone is visible.

**Recent checks** retains the last ten scheduled or save-triggered results per name in memory. A successful retry clears the current error. Failed entries are checked again every interval while healthy entries continue. Read-only tests never change the saved history. Restarting clears the in-memory history; the service journal keeps its own logs.

### DNS APIs

| Select | What to enter | Required API behavior |
| --- | --- | --- |
| JSON v3 | Base URL ending in `/api/json/v3`, API key, secret API key | Key-pair headers, `domain/listAll?domain=`, `dns/retrieveByNameType` and a content-only `dns/edit` by record ID |
| REST v4 | Base URL such as `https://dns.test/client/v4`, bearer token | Zone lookup via `zones?name=`, then filtered GET and PATCH under `zones/{zoneId}/dns_records` |
| DynDNS2 | For edits: a separate read API, full update URL, username and password or token | Same-origin JSON record lookup before every Basic-authenticated `hostname` and `myip` update |

Use the real URL from your provider. The `.test` examples are placeholders. A JSON response alone doesn't establish compatibility. JSON v3 and REST v4 verify one exact existing A record per name. An accepted edit with a warning counts as updated; check the provider's nameserver delegation.

Plain DynDNS2 has no record lookup operation. It supports monitoring through the system resolver, skips wildcards and cannot write on its own. To use it for edits, the provider must also offer a **separate read-only** HTTPS API on the same host and port with the [documented JSON contract](architecture.md#protocol-boundaries). Both paths receive the same Basic credentials. Never put an update URL in the lookup field.

### IP detection

- **Public IP lookup** works independently of the router. The server requests `https://api.ipify.org` by default. You can replace it with an HTTPS service that returns a single IPv4 address as plain text. A VPN or proxy can change the address the service sees.
- **Router API** reads an HTTPS JSON endpoint, optionally using `X-API-Key` or a bearer token. For `{"wan":{"ip":"…"}}`, use `wan.ip`. Numeric segments select array elements, e.g. `interfaces.0.ip`.
- For a **UniFi OS** gateway that supports the classic local API, try `https://192.168.1.1/proxy/network/api/s/default/stat/health`, path `wan-health`, and a local read-only API key. Substitute the gateway and site short name. This endpoint is firmware-dependent. The special path requires one healthy WAN. For a self-signed certificate, supply the leaf certificate's SHA-256 fingerprint verified through a trusted channel. Update the pin after certificate replacement.

A ping to the router only checks reachability. Private, shared CGNAT, loopback and reserved addresses are rejected. DNS cannot open firewall ports, bypass CGNAT, or make a VPN exit address accept incoming connections. Before retiring an old hostname, check the new one from outside your LAN after the TTL expires, and update any clients, certificates or aliases that reference it.

## Install or upgrade in an LXC

Target: **an existing Debian 13 x86-64 LXC with systemd**. Build on a trusted workstation from the project root:

```bash
bash scripts/package.sh
```

Copy both `artifacts/install.sh` and `artifacts/octodyndns-linux-x64.tar.gz` into one directory inside the container. From that directory, as root:

```bash
bash install.sh
```

For **curl installation**, host the same two files together in a trusted, versioned HTTPS directory. No public release host is configured here. Replace the example URL:

```bash
base=https://downloads.example.org/octodyndns/RELEASE
curl --proto '=https' -fsSL "$base/install.sh" -o install.sh
bash install.sh "$base"
```

Review the downloaded script first or verify it against your trusted copy. The generated script pins the archive SHA-256. A checksum in a script from the same server cannot protect against compromise of that server.

The installer checks for missing Debian runtime libraries, installs the self-contained app under `/opt/octodyndns`, and enables the unprivileged `octodyndns` service. Reinstalling preserves settings, including the write switch. An upgrade attempts to restore the previous release if startup verification fails. The script does not provision a container, change SSH settings, or open ports.

### Access and state

The admin page has **no login**. It binds only to IPv4 loopback. Use a dedicated, trusted container; users and processes with local access can configure DNS. With SSH access to the guest, run this on your workstation and then open the local URL above:

```bash
ssh -N -L 127.0.0.1:5080:127.0.0.1:5080 user@lxc-address
```

Keep port 5080 private. Credentials are stored in plaintext in `settings.json` with mode `0600` on Linux. Restrict backups accordingly. The installed state directory is `/var/lib/octodyndns` (mode `0700`). Local runs use the platform's local application data directory under `octodyndns`. `DDNS_STATE` overrides the directory and `DDNS_PORT` selects another loopback port for local runs. Keep state outside `wwwroot` and source control.

If you ran the single-record prototype, stop it before switching. Import its `settings.json` into the new state directory with the new service account as owner and mode `0600`. The old domain and relative name are combined on load with writes disabled. Test, then save to persist the new format.

```bash
systemctl status octodyndns
journalctl -u octodyndns -n 30
curl -fsS http://127.0.0.1:5080/status
curl -i http://127.0.0.1:5080/health
```

`/health` returns 200 when every configured entry was checked successfully, including monitor mode. It returns 503 for an empty list, before the first check, or on any failure. `/status` shows the saved mode and per-entry history. For a one-time, read-only check with your local settings, run `dotnet run --project src/DynamicDns -- --check`. It reports all entries and exits nonzero on any failure.

## Development

```bash
dotnet build OctoDynDNS.slnx -c Release -warnaserror
dotnet run --project tests/DynamicDns.Tests -c Release
```

The tests use built-in .NET APIs and local fixtures. The project has no explicit NuGet or npm dependencies. The SDK supplies Blazor's framework assets. The compiled Tailwind CSS is included; only UI changes require `bash scripts/css.sh` on Linux x64. It verifies the official standalone CLI against a pinned digest. Rebuild the self-contained release when .NET security patches arrive.

See [architecture.md](architecture.md) for the update rules and [AGENTS.md](AGENTS.md) for contributor requirements.
