# Native Relay preview (Rust)

This side-by-side candidate is **not the production Relay package yet**. It is
benchmarked against the optimized .NET Relay on identical Linux runners before
a packaging switch is considered.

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
- No installer/service changes in this preview. Do not copy the candidate
  binary over a production Relay without testing its exact configuration.
- Resource CI uses fake iptables tools in an isolated Linux network namespace,
  compares RSS/PSS and CPU with identical control traffic and smoke-tests the
  API. It does not measure real game packet throughput, kernel conntrack memory,
  or Tailscale itself.

Build: `cargo build --release --locked` (after committing the initial lockfile).
Tests: `cargo test --locked`.
