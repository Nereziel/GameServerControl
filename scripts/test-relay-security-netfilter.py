#!/usr/bin/env python3
"""Real packet/transaction tests for both packaged Relay implementations.
Run only as root under a disposable network namespace.
"""
import contextlib
import http.client
import json
import os
import shutil
from pathlib import Path
import subprocess
import sys
import tempfile
import time

PACKAGE = Path(sys.argv[1]).resolve()
TOKEN = 'ci-only-relay-security-token'
DEST = '198.51.100.1'
ALT = '198.51.100.3'
TARGET = '100.64.10.2'
ROUTE = {'serverId': 'world', 'targetAddress': TARGET, 'ports': [
    {'name': 'UDP', 'protocol': 'Udp', 'publicPort': 7777, 'targetPort': 8888},
    {'name': 'TCP', 'protocol': 'Tcp', 'publicPort': 7777, 'targetPort': 8888}]}
SETTINGS = {'strictForwarding': True, 'publicIpv4': DEST, 'leaseSeconds': 90}


def run(*args):
    return subprocess.check_output(args, text=True)


def api(method, path, body=None, expected=200, token=TOKEN):
    conn = http.client.HTTPConnection('127.0.0.1', 15101, timeout=30)
    try:
        conn.request(method, path, json.dumps(body) if body is not None else None,
                     {'Authorization': 'Bearer ' + token, 'Content-Type': 'application/json'})
        r = conn.getresponse()
        data = r.read()
        assert r.status == expected, (method, path, r.status, data)
        return json.loads(data) if data else None
    finally:
        conn.close()


@contextlib.contextmanager
def process(args, **kw):
    p = subprocess.Popen(args, **kw)
    try:
        yield p
    finally:
        if p.poll() is None:
            p.terminate()
            try:
                p.wait(timeout=30)
            except subprocess.TimeoutExpired:
                p.kill()
                p.wait()
                raise


@contextlib.contextmanager
def peer(local, remote, local_addr, peer_addr, default):
    with process(['unshare', '--net', 'sleep', '600']) as p:
        for _ in range(100):
            if os.readlink(f'/proc/{p.pid}/ns/net') != os.readlink('/proc/self/ns/net'):
                break
            time.sleep(.02)
        else:
            raise RuntimeError('Peer namespace did not start')
        run('ip', 'link', 'add', local, 'type', 'veth', 'peer', 'name', remote)
        run('ip', 'link', 'set', remote, 'netns', str(p.pid))
        run('ip', 'addr', 'add', local_addr, 'dev', local)
        run('ip', 'link', 'set', local, 'up')
        prefix = ['nsenter', '-t', str(p.pid), '-n']
        run(*prefix, 'ip', 'link', 'set', 'lo', 'up')
        run(*prefix, 'ip', 'addr', 'add', peer_addr, 'dev', remote)
        run(*prefix, 'ip', 'link', 'set', remote, 'up')
        run(*prefix, 'ip', 'route', 'add', 'default', 'via', default)
        yield prefix


def packet(client, dest, port, proto, allowed):
    code = '''import socket,sys
s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM if sys.argv[3]=="udp" else socket.SOCK_STREAM)
s.settimeout(.75)
try:
    s.connect((sys.argv[1],int(sys.argv[2])))
    s.sendall(b"gsc")
    assert s.recv(3)==b"gsc"
except (OSError,AssertionError):
    sys.exit(1)
'''
    r = subprocess.run([*client, 'python3', '-c', code, dest, str(port), proto], timeout=3)
    assert (r.returncode == 0) == allowed, (dest, port, proto, allowed, r.returncode)


@contextlib.contextmanager
def relay(env, implementation):
    env = dict(env, Relay__Implementation=implementation)
    with process([str(PACKAGE / 'GameServerControl.Relay')], env=env) as p:
        for _ in range(200):
            if p.poll() is not None:
                raise RuntimeError(f'{implementation} exited {p.returncode}')
            try:
                api('GET', '/api/health')
                break
            except (OSError, http.client.HTTPException):
                time.sleep(.05)
        else:
            raise RuntimeError('Relay startup timed out')
        yield p


server_code = '''import socket,threading,time
def serve(udp):
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM if udp else socket.SOCK_STREAM)
    s.bind(("100.64.10.2",8888))
    if not udp: s.listen()
    while True:
        if udp:
            data,addr=s.recvfrom(1024)
            s.sendto(data,addr)
        else:
            c,_=s.accept()
            with c: c.sendall(c.recv(1024))
for udp in (False,True): threading.Thread(target=serve,args=(udp,),daemon=True).start()
time.sleep(600)
'''

with tempfile.TemporaryDirectory() as tmp, peer('public0', 'client0', DEST+'/24', '198.51.100.2/24', DEST) as client, peer('tailscale0', 'game0', '100.64.10.1/24', TARGET+'/24', '100.64.10.1') as game:
    run('ip', 'addr', 'add', ALT+'/24', 'dev', 'public0')
    run('iptables', '-P', 'FORWARD', 'DROP')
    run('iptables', '-N', 'ufw-before-forward')
    run('iptables', '-A', 'ufw-before-forward', '-j', 'DROP')
    run('iptables', '-A', 'FORWARD', '-j', 'ufw-before-forward')
    run('iptables', '-N', 'UNRELATED_TEST')
    run('iptables', '-A', 'UNRELATED_TEST', '-j', 'RETURN')
    env = {k:v for k,v in os.environ.items() if not k.startswith(('ASPNETCORE_', 'Kestrel__', 'Relay__'))}
    backend='nft' if '(nf_tables)' in run('iptables','--version') else 'legacy'
    real_restore=shutil.which(f'iptables-{backend}-restore')
    assert real_restore
    restore=Path(tmp)/'restore'
    restore.write_text(f"""#!/usr/bin/env python3
import subprocess,sys
real={real_restore!r}
if '--version' in sys.argv:
    sys.exit(subprocess.call([real,*sys.argv[1:]]))
data=sys.stdin.read()
if '--test' not in sys.argv and '--to-destination 100.64.10.2:9999' in data:
    print('injected transaction failure',file=sys.stderr)
    sys.exit(1)
sys.exit(subprocess.run([real,*sys.argv[1:]],input=data,text=True).returncode)
""")
    restore.chmod(0o700)
    env.update(Relay__IptablesRestorePath=str(restore), Relay__Bind='http://127.0.0.1:15101', Relay__ApiToken=TOKEN,
               Relay__StatePath=str(Path(tmp)/'routes.json'), Relay__PublicInterface='public0',
               Relay__TailscaleInterface='tailscale0')
    with process([*game, 'python3', '-c', server_code]):
        time.sleep(.3)
        for implementation in ('native','dotnet'):
            with relay(env, implementation):
                api('GET','/api/security',token='invalid',expected=401)
                api('PUT','/api/security',dict(SETTINGS,publicIpv4=None),expected=400)
                api('PUT','/api/security',dict(SETTINGS,strictForwarding=False),expected=400)
                api('PUT','/api/security',SETTINGS)
                api('PUT','/api/routes/world',ROUTE)
                info=api('GET','/api/security')
                assert info['settings']==SETTINGS and info['diagnostics']['guardPresent'], info
                assert len(info['activeRoutes'])==1
                packet(client, DEST, 7777, 'udp', True)
                packet(client, DEST, 7777, 'tcp', True)
                # Mimic Tailscale restoring a broad ACCEPT ahead of the managed chains.
                run('iptables','-I','FORWARD','1','-j','ACCEPT')
                try:
                    packet(client, TARGET,8888,'udp',False)
                    packet(client, TARGET,8888,'tcp',False)
                    packet(client, ALT,7777,'udp',False)
                    packet(client, DEST,7777,'udp',True)
                    assert '-A UNRELATED_TEST -j RETURN' in run('iptables-save')
                    # nft guard drift must trigger repair even with no desired-route change.
                    run('nft','delete','table','inet','gsc_relay_guard')
                    api('PUT','/api/routes/world',ROUTE)
                    packet(client,TARGET,8888,'udp',False)
                    # Invalid transaction must not damage the active rules.
                    api('PUT','/api/routes/other',dict(ROUTE,serverId='other'),expected=400)
                    packet(client,DEST,7777,'tcp',True)
                    # Failure after deny guard installation must restore previous rules.
                    failed=dict(ROUTE,ports=[dict(ROUTE['ports'][0],targetPort=9999)])
                    api('PUT','/api/routes/world',failed,expected=502)
                    assert api('GET','/api/routes/world')['ports'][0]['targetPort']==8888
                    packet(client,DEST,7777,'udp',True)
                    packet(client,DEST,7777,'tcp',True)
                    external=['-p','tcp','-d',DEST,'--dport','7777','-j','DNAT','--to-destination',TARGET+':9999']
                    run('iptables','-t','nat','-A','PREROUTING',*external)
                    try:
                        assert any('Potential public-port conflict' in w for w in api('GET','/api/security')['diagnostics']['warnings'])
                    finally:
                        run('iptables','-t','nat','-D','PREROUTING',*external)
                    api('DELETE','/api/routes/world',expected=204)
                    packet(client,DEST,7777,'udp',False)
                    api('PUT','/api/routes/world',ROUTE)
                    if implementation=='native':
                        # Agent disappears. Lease expiry is bounded by the 30s reconcile tick.
                        deadline=time.monotonic()+126
                        while '--to-destination '+TARGET+':8888' in run('iptables-save'):
                            if time.monotonic()>deadline: raise AssertionError('Lease did not expire')
                            time.sleep(2)
                        assert len(api('GET','/api/security')['inactiveRoutes'])==1
                        packet(client,DEST,7777,'udp',False)
                        api('PUT','/api/routes/world',ROUTE)
                        packet(client,DEST,7777,'udp',True)
                finally:
                    run('iptables','-D','FORWARD','-j','ACCEPT')
            # Settings and desired route survive restart/implementation switch,
            # but a stale lease must not reopen an active port.
            with relay(env, 'dotnet' if implementation=='native' else 'native'):
                info=api('GET','/api/security')
                assert info['settings']==SETTINGS and len(info['inactiveRoutes'])==1, info
                packet(client,DEST,7777,'udp',False)
                api('PUT','/api/routes/world',ROUTE)
                packet(client,DEST,7777,'tcp',True)
                api('DELETE','/api/routes/world',expected=204)
    print('Both implementations: real TCP/UDP/DNAT, IP restriction, FORWARD DROP, broad ACCEPT bypass prevention, guard repair, lease expiry and cross-host restart OK.')
