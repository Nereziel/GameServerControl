# Native Linux Relay (Rust)

The standard installer-defined Tailnet HTTP Relay uses this statically linked Rust
implementation. The .NET Relay remains in the same package as a compatibility
fallback for custom hosting/TLS configuration.

- Single-threaded asynchronous HTTP control API; bounded blocking pool for
  serialized firewall commands. No game payload passes through this process.
- Same default Tailnet HTTP endpoints and bearer authentication, Relay env
  variables, existing route JSON (PascalCase or camelCase) and managed netfilter
  chains, port-range validation, 30-second recovery and shutdown flush.
- Duplicate desired routes verify drift without rewriting state. State is
  persisted with an atomic same-directory rename.
- The prototype refuses unsupported HTTPS binds rather than silently serving
  HTTP. Custom TLS deployments must remain on .NET until equivalent support
  is implemented or TLS is terminated by an explicitly configured proxy.
- Existing service path and state format are preserved. Set `Relay__Implementation=dotnet`
  in /etc/gameservercontrol-relay.env and restart to explicitly use the .NET fallback;
  auto is the default.
- Resource CI uses fake iptables tools in an isolated Linux network namespace,
  compares RSS/PSS and CPU with identical control traffic and smoke-tests the
  API. Separate real-netfilter tests exercise package migration and repair. Neither
  measures real game packet throughput, kernel conntrack memory,
  or Tailscale itself.

Build: `cargo build --release --locked --target x86_64-unknown-linux-musl`.
Tests: `cargo test --locked`.

## Reference measurement

The static musl package was compared to the optimized .NET fallback on the
same hosted Ubuntu runner (CI run 51867823107). With warmed API endpoints and
a 34-second idle sampling window:

| Metric | Optimized .NET | Static Rust |
|---|---:|---:|
| Median idle RSS (MiB) | 87.36 | 1.55 |
| Median idle PSS (MiB) | 69.56 | 1.54 |
| CPU seconds for 2000 health requests | 0.89 | 0.06 |
| Elapsed seconds for 2000 health requests | 0.479 | 0.17 |

These observations are not a production VPS guarantee; they exclude other
processes, kernel networking and Tailscale. CI also passed the real-netfilter
package migration, repair, restart and fallback test in an isolated namespace.

### VPS firewall security

In Agent WebUI → System → Network & Relay, open **Relay firewall security**.
Settings are VPS-wide (all Agents using the same Relay token). The authenticated
`GET/PUT /api/security` endpoint is available on both the Rust and .NET hosts.
Upgrade all Agents before enabling leases. Old Agents and old Relay hosts remain
compatible with the existing route API; an unconfigured VPS retains legacy forwarding.

* Saving VPS security settings requires `python3`, `nft` and the matching
  `iptables-{nft,legacy}-restore` program. Strict forwarding uses an independent nftables
  forward hook to deny unapproved public-interface ↔ Tailscale traffic, even
  if Tailscale moves an ACCEPT rule ahead of the iptables rules. Do not enable
  this mode on a shared exit node/subnet router unless this restriction is desired.
* VPS destination IPv4 is the IPv4 seen on ingress (may be private behind a
  provider NAT), not the DNS name or the Agent's displayed public address.
* Lease 0 disables expiry; 90–3600 seconds requires strict forwarding. 300
  seconds is a reasonable starting point. Updated Agents renew through their
  regular idempotent route PUT. The 30-second reconciliation loop removes
  expired routes, including existing forwarded flows in strict mode. After a
  restart saved routes are inactive until their Agent renews. The timeout is
  enforced by the running Relay; systemd restarts it after process failure.
* The state file remains compatible; VPS settings are stored next to it in
  `routes.json.security.json`. Both implementations read the same file.
  Explicitly disable strict mode before downgrading to a version that predates
  this feature (older versions cannot manage the independent guard).
* Saving the security settings opts into per-table `iptables-restore --noflush`
  transactions; strict mode temporarily installs a deny guard before updating
  tables and opens approved paths only after they succeed. On error the Relay
  attempts to restore its previous desired rules; never changes global policies
  or flushes a foreign chain. The helper is short-lived, not a resident process.
* Diagnostics list intended active/inactive routes, guard presence and possible
  mixed-backend conflicts; they do not prove reachability through every external
  firewall. No global firewall or Tailscale settings are changed automatically.
