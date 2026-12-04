# Failed upgrade recovery

The release installers now treat the stopped-service replacement, configuration copy, payload extraction, service registration and health validation as one failure boundary. A failed update restores the previous Agent (and Windows Runner payload when available) before restarting services that were running before the upgrade. The failed replacement is retained as a uniquely named `.failed-*` sibling instead of being recursively erased during rollback.

- An unresolved `.previous` directory blocks a new upgrade. It is never deleted at the beginning of a retry.
- A healthy candidate commits the upgrade before the old payload is removed.
- Linux preserves the prior installed systemd unit and restores it if the update fails; it does not enable automatic startup on a failed fresh installation.
- Windows stops replacement Agent and Runner services before attempting rollback. It restores the prior service image path when changed, keeps the existing startup mode, and only enables automatic startup for a verified fresh service. Runner ACLs are unchanged.
- Both installers serialize upgrades for their fixed service name. Windows stages verified archives in a restricted, randomly named ProgramData directory rather than the interactive user's TEMP.
- Previous-service restart is not the same as a successful authenticated health check. Verify the running version, API health and game/Runner status before declaring recovery complete.
- The tray helper and external installer prerequisites are not part of the Agent/Runner payload transaction. The original host may still need manual repair after a failed optional component installation.

If automatic rollback reports an error, do not immediately rerun the installer. Preserve the current, `.previous` and `.failed-*` directories and service configuration; back up their restricted state without exposing tokens or encryption keys. Review service logs from an elevated administrator/root session and restore the correct complete payload while affected services are stopped. A sudden process termination or power loss can interrupt a rename; the retry guard is deliberately non-destructive, rather than automatically guessing which payload is authoritative. Only remove retained failed directories after recovery has been verified.

The filesystem regression tests use disposable fixtures. The Linux hosted CI additionally exercises the complete release installer with the candidate binary payload, synthetic loopback configuration, local fixture downloads/checksums and a SteamCMD placeholder. It checks a clean systemd install, a successful upgrade, early extraction failure, failed health/version verification, retained recovery directories and authenticated service recovery. It must not be run on an installed host. Full Windows installer/Runner recovery and real game workloads remain separate validation exercises.
