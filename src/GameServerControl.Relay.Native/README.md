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
