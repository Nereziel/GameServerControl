#!/usr/bin/env python3
"""Compare Linux Relay packages using fake firewall commands (no real netfilter changes)."""
import argparse
import http.client
import json
import os
from pathlib import Path
import socket
import statistics
import subprocess
import tempfile
import time

TOKEN = "benchmark-token-not-a-real-secret"
ROUTE = {"serverId": "test", "targetAddress": "100.100.10.1", "ports": [
    {"name": "Game", "protocol": "Udp", "publicPort": 7777, "targetPort": 7777}
]}


def sample(pid):
    fields = {}
    for line in Path(f"/proc/{pid}/smaps_rollup").read_text().splitlines():
        if ":" in line:
            key, value = line.split(":", 1)
            if value.strip().endswith("kB"):
                fields[key] = int(value.split()[0])
    stat = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return fields["Rss"], fields["Pss"], int(stat[11]) + int(stat[12])


def profile(exe, verify):
    with tempfile.TemporaryDirectory(prefix="gsc-relay-profile-") as tmp:
        root = Path(tmp)
        rules = root / "rules"
        rules.write_text("*nat\n:PREROUTING ACCEPT [0:0]\n:GSC_RELAY_DNAT - [0:0]\n"
                         ":GSC_RELAY_SNAT - [0:0]\nCOMMIT\n*filter\n:FORWARD DROP [0:0]\n"
                         ":GSC_RELAY_FWD - [0:0]\nCOMMIT\n")
        calls = root / "calls"
        calls.touch()
        for name, body in (
            ("iptables", 'printf "%s\\n" "$*" >> "$GSC_TEST_CALLS"'),
            ("iptables-save", 'cat "$GSC_TEST_RULES"'),
        ):
            path = root / name
            path.write_text(f'#!/bin/sh\nif [ "$1" = "--version" ]; then echo "iptables v1.8.9 (nf_tables)"; exit 0; fi\n{body}\n')
            path.chmod(0o700)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        env = os.environ.copy()
        env.update({
            "Relay__Bind": f"http://127.0.0.1:{port}",
            "Relay__ApiToken": TOKEN, "Relay__StatePath": str(root / "state.json"),
            "Relay__PublicInterface": "test-public", "Relay__TailscaleInterface": "test-tail",
            "Relay__IptablesPath": str(root / "iptables"), "Relay__IptablesSavePath": str(root / "iptables-save"),
            "GSC_TEST_RULES": str(rules), "GSC_TEST_CALLS": str(calls),
            "Logging__LogLevel__Default": "Warning",
        })
        with (root / "log").open("w+") as log:
            proc = subprocess.Popen([str(exe.resolve())], env=env, stdout=log, stderr=log)
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)

            def request(method="GET", path="/api/health", data=None, token=TOKEN, expected=200):
                conn.request(method, path, body=json.dumps(data) if data is not None else None,
                             headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json"})
                result = conn.getresponse()
                body = result.read()
                assert result.status == expected, (method, path, result.status, body)
                return json.loads(body) if body else None

            try:
                deadline = time.monotonic() + 30
                while True:
                    try:
                        health = request()
                        break
                    except (OSError, http.client.HTTPException):
                        conn.close()
                        if proc.poll() is not None or time.monotonic() > deadline:
                            raise
                        time.sleep(.1)
                assert health["ipForwarding"], "Run inside a network namespace with IPv4 forwarding enabled."
                request(token="invalid", expected=401)
                request("PUT", "/api/routes/test", ROUTE)
                state = root / "state.json"
                before = state.stat().st_mtime_ns
                calls_before = len(calls.read_text().splitlines())
                for _ in range(5):
                    request("PUT", "/api/routes/test", ROUTE)
                no_op_commands = len(calls.read_text().splitlines()) - calls_before
                assert request()["routeSets"] == 1
                assert request("GET", "/api/routes/test")["targetAddress"] == ROUTE["targetAddress"]
                if verify:
                    assert no_op_commands == 0, f"Identical routes ran {no_op_commands} iptables commands"
                    assert state.stat().st_mtime_ns == before, "Identical routes rewrote state"
                    # Change only counters, then an actual rule; only the latter
                    # must cause the immediate idempotent request to repair.
                    rules.write_text(rules.read_text().replace("[0:0]", "[123:45678]"))
                    request("PUT", "/api/routes/test", ROUTE)
                    assert len(calls.read_text().splitlines()) == calls_before
                    rules.write_text(rules.read_text().replace(":FORWARD DROP", ":FORWARD ACCEPT"))
                    request("PUT", "/api/routes/test", ROUTE)
                    assert len(calls.read_text().splitlines()) > calls_before
                # Warm up authentication, routing, JSON and Kestrel JIT before
                # measuring steady idle memory and CPU with identical traffic.
                for _ in range(300):
                    request()
                idle = []
                first = sample(proc.pid)
                start = time.monotonic()
                # Span a 30-second periodic repair tick; collect peak and median.
                for _ in range(34):
                    time.sleep(1)
                    idle.append(sample(proc.pid))
                elapsed = time.monotonic() - start
                idle_cpu = (idle[-1][2] - first[2]) / os.sysconf("SC_CLK_TCK") / elapsed * 100
                start = time.monotonic()
                first = sample(proc.pid)
                for _ in range(2000):
                    request()
                load = sample(proc.pid)
                elapsed_load = time.monotonic() - start
                request("DELETE", "/api/routes/test", expected=204)
                assert request()["routeSets"] == 0
                return {
                    "idle_rss_mib": round(statistics.median(x[0] for x in idle) / 1024, 2),
                    "idle_pss_mib": round(statistics.median(x[1] for x in idle) / 1024, 2),
                    "peak_idle_rss_mib": round(max(x[0] for x in idle) / 1024, 2),
                    "idle_cpu_percent_one_core": round(idle_cpu, 3),
                    "health_2000_cpu_seconds": round((load[2] - first[2]) / os.sysconf("SC_CLK_TCK"), 3),
                    "health_2000_wall_seconds": round(elapsed_load, 3),
                    "identical_put_iptables_commands": no_op_commands,
                }
            except Exception:
                log.seek(0)
                print(log.read())
                raise
            finally:
                conn.close()
                proc.terminate()
                try:
                    proc.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    args = parser.parse_args()
    base = profile(args.baseline, False)
    candidate = profile(args.candidate, True)
    print("RELAY_PROFILE " + json.dumps({"baseline": base, "candidate": candidate}, sort_keys=True))
    print("| Metric | Baseline | Candidate |")
    print("|---|---:|---:|")
    for key in base:
        print(f"| {key} | {base[key]} | {candidate[key]} |")


if __name__ == "__main__":
    main()
