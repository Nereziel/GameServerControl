# CI validation

The Build and Runtime integration tests workflows keep their existing Windows
and Linux checks on every pull request and push to main/master.

- Every run: build, cross-platform runtime integration tests (including the real
  Windows maintenance callback), WebUI/Cloudflare tests, security, backup and
  profile contracts, installer syntax/integrity/ACL checks, and a self-contained
  Agent startup smoke test.
- Full package validation additionally exercises the native service upgrade
  from v1.2.1, the 120-second stability soak, complete Windows/Linux installers,
  and failure recovery/rollback. This runs for packaging, service, security,
  workflow and build/dependency input changes (see scripts/ci-full-checks.mjs),
  scheduled builds (daily at 02:23 UTC), and manual Build runs.
- The decision is based on the checked-out commit and its PR base or push
  predecessor, including deleted/renamed files. Missing or divergent history
  falls back to full checks. Fast mode is selected only by an explicit false
  result. There are no workflow-level path filters on required build checks.
- Release (including validate-only runs) keeps the cross-platform runtime
  tests, validation, actual tagged Windows/Linux package smoke, 120-second
  service upgrade/soak and complete installer/rollback checks unconditionally.
  No PR scope decision can bypass them.
- Agent soak test can still be dispatched separately for extended stability
  verification. Its existing targeted PR trigger is unchanged.
- Dependency caches are OS/architecture and dependency-input keyed; npm caches
  only downloads, not node_modules. Restores and npm ci still run. Build output
  is not cached, so a stale executable cannot replace a fresh build.

To run the entire build suite on demand, use Actions > Build > Run workflow.
To validate release assets without publishing, use Release with validate_only.
