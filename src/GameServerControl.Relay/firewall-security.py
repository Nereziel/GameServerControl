#!/usr/bin/env python3
"""Shared, short-lived firewall transaction helper for both Relay hosts.
Only GameServerControl chains/table are managed; never change global policy.
"""
import ipaddress
import json
import re
import shlex
import subprocess
import sys

DNAT, SNAT, FWD = 'GSC_RELAY_DNAT', 'GSC_RELAY_SNAT', 'GSC_RELAY_FWD'
TABLE = 'gsc_relay_guard'


def execute(exe, *args, data=None, check=True):
    p = subprocess.run([exe, *args], input=data, text=True, capture_output=True, timeout=15)
    if check and p.returncode:
        raise RuntimeError(f'{exe} {args[0] if args else ""}: {p.stderr.strip()}')
    return p


def address(value):
    return str(ipaddress.IPv4Address(value))


def iface(value):
    if not re.fullmatch(r'[a-zA-Z0-9_.:-]{1,15}', value):
        raise ValueError('Invalid interface name')
    return value


def port_range(port, key, sep=':'):
    lo = int(port[key + 'Port'])
    hi = int(port.get(key + 'EndPort') or lo)
    if not 1 <= lo <= hi <= 65535:
        raise ValueError('Invalid port range')
    return str(lo) if lo == hi else f'{lo}{sep}{hi}'


def prepare(data):
    ipt, save = data['iptables'], data['iptablesSave']
    public, tail = iface(data['publicInterface']), iface(data['tailscaleInterface'])
    if public == tail:
        raise ValueError('Relay interfaces must differ')
    settings = data['settings']
    strict = settings['strictForwarding']
    dst = address(settings['publicIpv4']) if settings.get('publicIpv4') else None
    if strict and not dst:
        raise ValueError('Strict forwarding requires the VPS destination IPv4 address')
    return ipt, save, public, tail, strict, dst


def nft_table(public, tail, strict, dst, routes):
    # Independent base chain: ACCEPT in a Tailscale/UFW chain cannot bypass DROP.
    # An ACCEPT here only allows subsequent base chains to make their own decision.
    lines = [f'add table inet {TABLE}', f'delete table inet {TABLE}']
    if not strict:
        return '\n'.join(lines) + '\n'
    lines += [f'add table inet {TABLE}',
              f'add chain inet {TABLE} forward {{ type filter hook forward priority -10; policy accept; }}',
              f'add rule inet {TABLE} forward iifname "{public}" oifname "{tail}" ip saddr 100.64.0.0/10 drop']
    for route in routes:
        target = address(route['targetAddress'])
        for p in route['ports']:
            proto = p['protocol'].lower()
            if proto not in ('tcp', 'udp'):
                raise ValueError('Invalid protocol')
            original = port_range(p, 'public', '-')
            mapped = port_range(p, 'target', '-')
            match = f'ct status dnat ct original ip daddr {dst} ct original proto-dst {original}'
            lines += [
                f'add rule inet {TABLE} forward iifname "{public}" oifname "{tail}" meta l4proto {proto} ct direction original {match} ip daddr {target} {proto} dport {mapped} ct state new,established accept',
                f'add rule inet {TABLE} forward iifname "{tail}" oifname "{public}" meta l4proto {proto} ct direction reply {match} ip saddr {target} {proto} sport {mapped} ct state established accept',
            ]
    lines += [f'add rule inet {TABLE} forward iifname "{public}" oifname "{tail}" drop',
              f'add rule inet {TABLE} forward iifname "{tail}" oifname "{public}" drop']
    return '\n'.join(lines) + '\n'


def restore_program(data, snapshot):
    ipt, save, public, tail, strict, dst = prepare(data)
    nat = [f'-F {DNAT}', f'-F {SNAT}']
    fwd = [f'-F {FWD}']
    def jump(lines, anchor, chain):
        # Remove exact managed duplicate jumps, then put one at the front.
        lines.extend(f'-D {anchor} -j {chain}' for line in snapshot.splitlines()
                     if line == f'-A {anchor} -j {chain}')
        lines.append(f'-I {anchor} 1 -j {chain}')
    jump(nat, 'PREROUTING', DNAT)
    jump(nat, 'POSTROUTING', SNAT)
    # Strict mode's independent guard handles Tailscale's changing order.
    # Direct FORWARD attachment also works with a default DROP policy.
    ufw = ':ufw-before-forward ' in snapshot
    anchor = 'FORWARD' if strict or not ufw else 'ufw-before-forward'
    for old in ('FORWARD', 'ufw-before-forward'):
        if old != anchor:
            fwd.extend(f'-D {old} -j {FWD}' for line in snapshot.splitlines()
                       if line == f'-A {old} -j {FWD}')
    jump(fwd, anchor, FWD)
    if not strict:
        fwd.append(f'-A {FWD} -i {tail} -o {public} -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT')
    for route in data['routes']:
        target = address(route['targetAddress'])
        for p in route['ports']:
            proto = p['protocol'].lower()
            if proto not in ('tcp', 'udp'):
                raise ValueError('Invalid protocol')
            original, mapped = port_range(p, 'public'), port_range(p, 'target')
            destination = target + ':' + port_range(p, 'target', '-')
            addr = f' -d {dst}' if dst else ''
            scoped = f' --ctorigdst {dst}' if dst else ''
            ct = f'-m conntrack --ctstate DNAT --ctdir ORIGINAL --ctorigdstport {original}{scoped}'
            nat.append(f'-A {DNAT} -i {public}{addr} -p {proto} --dport {original} -j DNAT --to-destination {destination}')
            nat.append(f'-A {SNAT} -o {tail} -p {proto} -d {target} --dport {mapped} {ct} -j MASQUERADE')
            fwd.append(f'-A {FWD} -i {public} -o {tail} -p {proto} -d {target} --dport {mapped} {ct} -j ACCEPT')
            if strict:
                fwd.append(f'-A {FWD} -i {tail} -o {public} -p {proto} -s {target} --sport {mapped} -m conntrack --ctstate DNAT --ctdir REPLY --ctorigdstport {original}{scoped} -j ACCEPT')
    return '\n'.join(['*nat', f':{DNAT} - [0:0]', f':{SNAT} - [0:0]', *nat, 'COMMIT',
                      '*filter', f':{FWD} - [0:0]', *fwd, 'COMMIT', ''])


def backend(version):
    for name in ('nf_tables', 'legacy'):
        if f'({name})' in version:
            return name
    raise RuntimeError('Unknown iptables backend')


def tool_backend(exe):
    output = execute(exe, '--version')
    return backend(output.stdout + output.stderr)


def apply(data):
    ipt, save, public, tail, strict, dst = prepare(data)
    # Discover matching restore tool rather than accidentally updating the other backend.
    ver = tool_backend(ipt)
    if tool_backend(save) != ver:
        raise RuntimeError('iptables and iptables-save use different backends')
    restore = data.get('iptablesRestore') or ('iptables-nft-restore' if ver == 'nf_tables' else 'iptables-legacy-restore')
    if tool_backend(restore) != ver:
        raise RuntimeError('iptables and iptables-restore use different backends')
    snapshot = execute(save).stdout
    program = restore_program(data, snapshot)
    guard = nft_table(public, tail, strict, dst, data['routes'])
    # Preflight both parsers before touching live state.
    execute(restore, '--test', '--noflush', '-w', '5', data=program)
    # Always preflight nft, including when disabling strict mode. Otherwise
    # a missing nft executable or permission failure could leave a stale guard
    # while falsely reporting that it had been disabled.
    execute('nft', '-c', '-f', '-', data=guard)
    if strict:
        # Fail closed between table commits, even if a subsequent operation fails.
        execute('nft', '-f', '-', data=nft_table(public, tail, True, dst, []))
    execute(restore, '--noflush', '-w', '5', data=program)
    execute('nft', '-f', '-', data=guard)


def conflict_warnings(snapshot, data):
    """Conservative warning for external DNAT/REDIRECT rules overlapping a desired public port.
    Never attempt to remove foreign rules; conditions/chain reachability may be complex.
    """
    _, _, public, _, strict, dst = prepare(data)
    desired = [(p['protocol'].lower(), int(p['publicPort']), int(p.get('publicEndPort') or p['publicPort']))
               for route in data['routes'] for p in route['ports']]
    result = []
    for line in snapshot.splitlines():
        if not line.startswith('-A '):
            continue
        args = shlex.split(line)
        chain = args[1]
        if chain == DNAT:
            continue
        def value(*keys):
            return next((args[i+1] for i,a in enumerate(args[:-1]) if a in keys), None)
        if value('-j','--jump') not in ('DNAT','REDIRECT'):
            continue
        incoming = value('-i','--in-interface')
        if incoming and not incoming.endswith('+') and incoming != public and '!' not in args:
            continue
        dest = value('-d','--destination')
        if dst and dest and '!' not in args:
            try:
                if ipaddress.IPv4Address(dst) not in ipaddress.IPv4Network(dest, strict=False):
                    continue
            except ValueError:
                pass
        proto = value('-p','--protocol')
        ports = value('--dport','--destination-port','--dports','--destination-ports')
        ranges = [(1,65535)]
        if ports and '!' not in args:
            try:
                ranges = [(int(x.split(':')[0] or 1),int(x.split(':')[-1] or 65535)) for x in ports.split(',')]
            except ValueError:
                ranges = [(1,65535)]
        if any((proto in (None,'all',p) or '!' in args) and any(lo<=b and a<=hi for a,b in ranges)
               for p,lo,hi in desired):
            result.append(f'Potential public-port conflict with external NAT rule in {chain}.')
    if not strict and any(line.startswith('-A FORWARD ') and (' -j ACCEPT' in line or ' -j ts-forward' in line)
                          for line in snapshot.splitlines()):
        result.append('FORWARD contains external accept rules; only strict mode independently enforces the Relay allowlist.')
    return list(dict.fromkeys(result))


def diagnostics(data):
    ipt, save, public, tail, strict, dst = prepare(data)
    active = tool_backend(ipt)
    snapshot = execute(save).stdout
    warnings = conflict_warnings(snapshot, data)
    policy = next((line.split()[1] for line in snapshot.splitlines() if line.startswith(':FORWARD ')), 'unknown')
    other = 'iptables-legacy-save' if active == 'nf_tables' else 'iptables-nft-save'
    try:
        p = execute(other, check=False)
        if p.returncode == 0 and any(line.startswith('-A ') or re.match(r'^:\S+ DROP ', line) for line in p.stdout.splitlines()):
            warnings.append('The other iptables backend also contains active rules; check for conflicts.')
    except FileNotFoundError:
        pass
    try:
        p = execute('nft', 'list', 'table', 'inet', TABLE, check=False)
        guard = p.returncode == 0 and 'hook forward' in p.stdout and p.stdout.count(' drop') >= 2
    except FileNotFoundError:
        guard = False
        warnings.append('nftables is unavailable; security transactions require nft.')
    if strict and not guard:
        warnings.append('Strict forwarding guard is missing.')
    return {'backend': active, 'guardPresent': guard, 'forwardPolicy': policy, 'warnings': warnings}


if __name__ == '__main__':
    try:
        data = json.load(sys.stdin)
        if sys.argv[1] == 'apply':
            apply(data)
        elif sys.argv[1] == 'diagnostics':
            print(json.dumps(diagnostics(data)))
        else:
            raise ValueError('Unknown operation')
    except Exception as e:
        print(str(e), file=sys.stderr)
        sys.exit(1)
