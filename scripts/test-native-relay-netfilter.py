#!/usr/bin/env python3
"""Exercise the staged native package with real iptables in a disposable netns."""
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

package = Path(sys.argv[1]).resolve()
token = "ci-only-real-netfilter-token"
route = {"serverId": "world", "targetAddress": "100.64.10.2", "ports": [
    {"name": "UDP", "protocol": "Udp", "publicPort": 7777, "targetPort": 8888},
    {"name": "TCP", "protocol": "Tcp", "publicPort": 7777, "targetPort": 8888},
]}
def run(*args):
    return subprocess.check_output(args, text=True)
def rules():
    return run("iptables-save")
def request(method, path, body=None, auth=token, expected=200):
    conn = http.client.HTTPConnection("127.0.0.1", 15100, timeout=10)
    try:
        conn.request(method, path, json.dumps(body) if body is not None else None,
                     {"Authorization": "Bearer " + auth, "Content-Type": "application/json"})
        response = conn.getresponse()
        data = response.read()
        assert response.status == expected, (method, path, response.status, data)
        return json.loads(data) if data else None
    finally:
        conn.close()
def start(env):
    p = subprocess.Popen([str(package / "GameServerControl.Relay")], env=env)
    try:
        for _ in range(100):
            if p.poll() is not None:
                raise RuntimeError(f"Relay exited {p.returncode}")
            try:
                request("GET", "/api/health")
                return p
            except (OSError, http.client.HTTPException):
                time.sleep(.1)
        raise TimeoutError("Relay API startup")
    except Exception:
        stop(p)
        raise
def stop(p):
    p.terminate()
    try:
        p.wait(timeout=15)
    except subprocess.TimeoutExpired:
        p.kill()
        p.wait()
        raise
    assert p.returncode == 0, p.returncode
def wait_rules(fragment):
    for _ in range(100):
        if fragment in rules():
            return
        time.sleep(.1)
    raise AssertionError(f"Missing rule: {fragment}")
with tempfile.TemporaryDirectory() as tmp:
    state = Path(tmp) / "routes.json"
    # Real migration format emitted by the current .NET state store.
    state.write_text(json.dumps([{"ServerId": "world", "TargetAddress": "100.64.10.2", "Ports": [
        {"Name": "UDP", "Protocol": "Udp", "PublicPort": 7777, "PublicEndPort": None, "TargetPort": 8888, "TargetEndPort": None},
        {"Name": "TCP", "Protocol": "Tcp", "PublicPort": 7777, "PublicEndPort": None, "TargetPort": 8888, "TargetEndPort": None},
    ]}]))
    env = {k:v for k,v in os.environ.items() if not k.startswith(("ASPNETCORE_", "Kestrel__", "Relay__"))}
    env.update({"Relay__Bind": "http://127.0.0.1:15100", "Relay__ApiToken": token,
        "Relay__StatePath": str(state), "Relay__PublicInterface": "public0", "Relay__TailscaleInterface": "tailscale0"})
    # No host network is touched: run this script only under unshare --net.
    run("iptables", "-N", "ufw-before-forward")
    # Keep an unrelated rule, to prove repairs do not flush foreign chains.
    run("iptables", "-N", "UNRELATED_TEST")
    run("iptables", "-A", "UNRELATED_TEST", "-j", "RETURN")
    p = start(env)
    try:
        assert Path(f"/proc/{p.pid}/exe").resolve().name == "GameServerControl.Relay.Native"
        assert request("GET", "/api/health")["routeSets"] == 1
        request("GET", "/api/routes", auth="invalid", expected=401)
        wait_rules("--to-destination 100.64.10.2:8888")
        current = rules()
        assert "-A ufw-before-forward -j GSC_RELAY_FWD" in current
        assert "-A UNRELATED_TEST -j RETURN" in current
        assert "-p udp" in current and "-p tcp" in current
        before = state.stat().st_mtime_ns
        request("PUT", "/api/routes/world", route)
        assert state.stat().st_mtime_ns == before
        run("iptables", "-t", "nat", "-F", "GSC_RELAY_DNAT")
        request("PUT", "/api/routes/world", route)
        wait_rules("--to-destination 100.64.10.2:8888")
        bad = dict(route, serverId="conflict")
        request("PUT", "/api/routes/conflict", bad, expected=400)
        request("DELETE", "/api/routes/world", expected=204)
        assert "--to-destination 100.64.10.2:8888" not in rules()
        assert "-A UNRELATED_TEST -j RETURN" in rules()
        request("PUT", "/api/routes/world", route)
    finally:
        stop(p)
    assert "--to-destination 100.64.10.2:8888" not in rules()
    p = start(env)
    try:
        wait_rules("--to-destination 100.64.10.2:8888")
        assert request("GET", "/api/routes/world")["targetAddress"] == "100.64.10.2"
    finally:
        stop(p)
    env["Relay__Implementation"] = "dotnet"
    p = start(env)
    try:
        assert Path(f"/proc/{p.pid}/exe").resolve().name == "GameServerControl.Relay.Dotnet"
        assert request("GET", "/api/routes/world")["targetAddress"] == "100.64.10.2"
    finally:
        stop(p)
print("Native packaged Relay: real netfilter, migration, authentication, conflicts, repair, shutdown, restart and .NET fallback OK.")
