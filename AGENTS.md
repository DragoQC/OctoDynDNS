# OctoDynDNS contributor rules

Read [README.md](README.md) and [architecture.md](architecture.md) before making changes.

## Keep it small

- One ASP.NET Core / Blazor Server app on .NET 10 LTS. Keep DNS protocols independent from IP detection. Support a standalone public lookup without router credentials.
- **Always use explicit C# types**, including locals, loops, `out` arguments, tests and Razor code. Use `var` only when the language strictly requires it. Prefer named types over anonymous types. Keep `IDE0008` enforced as a build error.
- Minimize dependencies for supply-chain safety. Baseline: zero explicit NuGet references, zero npm dependencies, one checksum-pinned Tailwind CLI for CSS rebuilds. Use the platform first. Obtain approval before adding packages, transitive dependency trees or remote scripts.
- Use protocol names and configurable URLs. Never hard-code or list DNS provider brands, hosts or keys in code, examples or UI. Implement compatible APIs under `Providers/` and document exact request/response requirements.
- One configured provider serves multiple full DNS names across zones. Keep the apex, wildcard and individual names independent. Verify exact existing records before editing. A failure must leave other entries running and be checked again on schedule. Preserve useful per-name history without exposing provider payloads.

## Safety

- Monitor by default. Test and `--check` must never mutate DNS, even when an API uses GET for edits. Reject ambiguous records and non-public addresses. Preserve DNS metadata. Never silently change sources.
- Confine secrets to the configured endpoint. Keep redirects off, TLS verification on, and router pins isolated. Do not print keys, raw provider responses or credential-bearing requests. Never serve state as static files.
- Preserve loopback-only administration, unprivileged service execution and state on upgrades. Do not deploy, publish, access live credentials or modify DNS during development without explicit authorization.

## UI

- Use native controls and interactive server components. Keep labels, keyboard focus, errors and busy states accessible. Maintain English and French, light and dark themes.
- Maintain `Styles/site.css`, the shared 4px spacing rhythm, `--gutter`, `--inset` and semantic theme colors. Use complete Tailwind class names in Razor. Rebuild via `bash scripts/css.sh`; include generated `wwwroot/app.css` and never hand-edit it. Verify version and release checksum before a CLI update.
- Check the affected states in a browser at 320, 390, 768 and 1440px, short landscape and zoom. Verify wrapping, contrast, keyboard access and actual network behavior with fixtures.

## Verification

```bash
dotnet build OctoDynDNS.slnx -c Release -warnaserror
dotnet run --project tests/DynamicDns.Tests -c Release --no-build
dotnet format OctoDynDNS.slnx whitespace --verify-no-changes --no-restore
bash -n install.sh
bash -n scripts/css.sh
bash -n scripts/package.sh
```

Run `bash scripts/package.sh` for release changes. Test checksum rejection, configuration preservation and rollback in isolation. Keep the packaged runtime patch current. Report which tests used fixtures and any missing live verification.
