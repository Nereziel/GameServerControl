use crate::{Port, Protocol, Route, SecuritySettings};
use std::io::Write;
use serde_json::{Value, json};
use std::net::Ipv4Addr;
use std::process::Command;

const DNAT: &str = "GSC_RELAY_DNAT";
const SNAT: &str = "GSC_RELAY_SNAT";
const FWD: &str = "GSC_RELAY_FWD";

type Result<T> = std::result::Result<T, String>;

pub struct Firewall {
    pub executable: String,
    pub save_executable: String,
    pub public: String,
    pub tailscale: String,
    pub allow_non_tailscale: bool,
    pub security: Option<SecuritySettings>,
    pub restore_executable: Option<String>,
    backend_matches: Option<bool>,
    cached: Option<(Vec<Route>, String)>,
}

pub fn validate(routes: &[Route], allow_non_tailscale: bool) -> Result<()> {
    let mut ports = Vec::new();
    for route in routes {
        if route.server_id.trim().is_empty() {
            return Err("ServerId is required.".into());
        }
        let target: Ipv4Addr = route.target_address.parse().map_err(|_| "Invalid IPv4 relay target.")?;
        let octets = target.octets();
        if !allow_non_tailscale && !(octets[0] == 100 && (64..=127).contains(&octets[1])) {
            return Err("Relay target is outside Tailscale CGNAT range 100.64.0.0/10.".into());
        }
        for port in &route.ports {
            let public_end = port.public_end_port.unwrap_or(port.public_port);
            let target_end = port.target_end_port.unwrap_or(port.target_port);
            if port.public_port == 0 || port.target_port == 0 ||
                public_end < port.public_port || target_end < port.target_port ||
                public_end - port.public_port != target_end - port.target_port {
                return Err(format!("Invalid or unequal relay port range for {}/{}.", route.server_id, port.name));
            }
            ports.push((port.protocol, port.public_port, public_end, &route.server_id, &port.name));
        }
    }
    ports.sort_unstable_by_key(|p| (p.0, p.1));
    for pair in ports.windows(2) {
        if pair[0].0 == pair[1].0 && pair[1].1 <= pair[0].2 {
            return Err(format!("Public relay port conflict: {}/{} overlaps {}/{}.",
                pair[0].3, pair[0].4, pair[1].3, pair[1].4));
        }
    }
    Ok(())
}

pub fn stable_snapshot(output: &str) -> Option<String> {
    let mut result = String::with_capacity(output.len());
    let (mut nat, mut filter, mut in_table) = (false, false, false);
    for line in output.lines().map(str::trim).filter(|l| !l.is_empty() && !l.starts_with('#')) {
        if line.starts_with('*') {
            if in_table { return None; }
            in_table = true;
            nat |= line == "*nat";
            filter |= line == "*filter";
        } else if line == "COMMIT" {
            if !in_table { return None; }
            in_table = false;
        } else if !in_table {
            return None;
        }
        let mut stable = line;
        if line.starts_with(':') && line.ends_with(']') {
            if let Some((prefix, counters)) = line[..line.len()-1].rsplit_once(" [") {
                if let Some((packets, bytes)) = counters.split_once(':') {
                    if !packets.is_empty() && !bytes.is_empty() &&
                        packets.bytes().all(|c| c.is_ascii_digit()) &&
                        bytes.bytes().all(|c| c.is_ascii_digit()) {
                        stable = prefix;
                    }
                }
            }
        }
        result.push_str(stable);
        result.push('\n');
    }
    if in_table || !nat || !filter { None } else { Some(result) }
}

impl Firewall {
    pub fn new(executable: String, save_executable: String, public: String, tailscale: String, allow_non_tailscale: bool) -> Self {
        Self { executable, save_executable, public, tailscale, allow_non_tailscale,
            security: None, restore_executable: None, backend_matches: None, cached: None }
    }

    fn output(exe: &str, args: &[&str]) -> Result<(bool, String)> {
        let out = Command::new(exe).args(args).output().map_err(|e| format!("Could not start {exe}: {e}"))?;
        let mut text = String::from_utf8_lossy(&out.stdout).into_owned();
        text.push_str(&String::from_utf8_lossy(&out.stderr));
        Ok((out.status.success(), text))
    }

    fn run(&self, args: &[&str]) -> Result<()> {
        let (ok, text) = Self::output(&self.executable, args)?;
        if !ok { return Err(format!("iptables failed: {text}")); }
        Ok(())
    }

    fn check(&self, args: &[&str]) -> Result<bool> {
        Self::output(&self.executable, args).map(|r| r.0)
    }

    fn snapshot(&mut self) -> Option<String> {
        if self.backend_matches.is_none() {
            let versions = Self::output(&self.executable, &["--version"]).ok()
                .zip(Self::output(&self.save_executable, &["--version"]).ok());
            self.backend_matches = Some(versions.is_some_and(|((a, av), (b, bv))|
                a && b && ["(nf_tables)", "(legacy)"].iter().any(|backend| av.contains(*backend) && bv.contains(*backend))));
        }
        if self.backend_matches != Some(true) { return None; }
        let (ok, text) = Self::output(&self.save_executable, &[]).ok()?;
        if !ok { return None; }
        let mut fingerprint = stable_snapshot(&text)?;
        if self.security.as_ref().is_some_and(|s| s.strict_forwarding) {
            let (ok, guard) = Self::output("nft", &["list", "table", "inet", "gsc_relay_guard"]).ok()?;
            if !ok { return None; }
            fingerprint.push_str(&guard);
        }
        Some(fingerprint)
    }

    fn chain(&self, table: Option<&str>, chain: &str) -> Result<()> {
        let mut args = table.map_or_else(Vec::new, |t| vec!["-t", t]);
        let base_len = args.len();
        args.extend(["-S", chain]);
        if !self.check(&args)? {
            args[base_len] = "-N";
            self.run(&args)?;
        }
        Ok(())
    }

    fn jump(&self, table: Option<&str>, anchor: &str, target: &str) -> Result<()> {
        let mut args = table.map_or_else(Vec::new, |t| vec!["-t", t]);
        let base_len = args.len();
        args.extend(["-C", anchor, "-j", target]);
        if !self.check(&args)? {
            args.truncate(base_len);
            args.extend(["-I", anchor, "1", "-j", target]);
            self.run(&args)?;
        }
        Ok(())
    }

    pub fn security_tool(&self, action: &str, routes: &[Route]) -> Result<Value> {
        let path = std::env::current_exe().map_err(|e| e.to_string())?.with_file_name("firewall-security.py");
        let body = json!({"iptables": self.executable, "iptablesSave": self.save_executable,
            "iptablesRestore": self.restore_executable, "publicInterface": self.public, "tailscaleInterface": self.tailscale,
            "settings": self.security.clone().unwrap_or_default(), "routes": routes});
        let mut child = Command::new("python3").arg(path).arg(action)
            .stdin(std::process::Stdio::piped()).stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::piped()).spawn().map_err(|e| e.to_string())?;
        child.stdin.take().ok_or("Missing helper stdin")?.write_all(body.to_string().as_bytes()).map_err(|e| e.to_string())?;
        let out = child.wait_with_output().map_err(|e| e.to_string())?;
        if !out.status.success() { return Err(String::from_utf8_lossy(&out.stderr).into_owned()); }
        if action == "apply" { return Ok(Value::Null); }
        serde_json::from_slice(&out.stdout).map_err(|e| e.to_string())
    }

    pub fn ensure(&mut self, routes: &[Route]) -> Result<()> {
        // Snapshot comparisons are tied to the desired state, not just rules.
        if self.cached.as_ref().is_some_and(|(desired, _)| desired == routes) {
            let current = self.snapshot();
            if current.as_ref() == self.cached.as_ref().map(|(_, rules)| rules) {
                return Ok(());
            }
        }
        self.rebuild(routes)
    }

    pub fn rebuild(&mut self, routes: &[Route]) -> Result<()> {
        validate(routes, self.allow_non_tailscale)?;
        if self.public.trim().is_empty() || self.tailscale.trim().is_empty() {
            return Err("Relay interfaces are required.".into());
        }
        self.cached = None;
        if self.security.is_some() {
            self.security_tool("apply", routes)?;
        } else {
        self.chain(Some("nat"), DNAT)?;
        self.chain(Some("nat"), SNAT)?;
        self.chain(None, FWD)?;
        self.jump(Some("nat"), "PREROUTING", DNAT)?;
        self.jump(Some("nat"), "POSTROUTING", SNAT)?;
        let anchor = if self.check(&["-S", "ufw-before-forward"])? { "ufw-before-forward" } else { "FORWARD" };
        self.jump(None, anchor, FWD)?;
        self.run(&["-t", "nat", "-F", DNAT])?;
        self.run(&["-t", "nat", "-F", SNAT])?;
        self.run(&["-F", FWD])?;
        self.run(&["-A", FWD, "-i", &self.tailscale, "-o", &self.public, "-m", "conntrack",
            "--ctstate", "ESTABLISHED,RELATED", "-j", "ACCEPT"])?;
        for route in routes {
            let mut ports: Vec<&Port> = route.ports.iter().collect();
            ports.sort_by_key(|p| (p.protocol, p.public_port));
            for port in ports {
                let proto = match port.protocol { Protocol::Tcp => "tcp", Protocol::Udp => "udp" };
                let public = port_spec(port.public_port, port.public_end_port, ":");
                let target = port_spec(port.target_port, port.target_end_port, ":");
                let dest = format!("{}:{}", route.target_address, port_spec(port.target_port, port.target_end_port, "-"));
                let mut comment = format!("gsc:{}:{}", route.server_id, port.name);
                while comment.len() > 180 { comment.pop(); }
                self.run(&["-t", "nat", "-A", DNAT, "-i", &self.public, "-p", proto,
                    "--dport", &public, "-m", "comment", "--comment", &comment, "-j", "DNAT", "--to-destination", &dest])?;
                self.run(&["-t", "nat", "-A", SNAT, "-o", &self.tailscale, "-p", proto,
                    "-d", &route.target_address, "--dport", &target, "-m", "comment", "--comment", &comment, "-j", "MASQUERADE"])?;
                self.run(&["-A", FWD, "-i", &self.public, "-o", &self.tailscale, "-p", proto,
                    "-d", &route.target_address, "--dport", &target, "-m", "conntrack",
                    "--ctstate", "NEW,ESTABLISHED,RELATED", "-m", "comment", "--comment", &comment, "-j", "ACCEPT"])?;
            }
        }
        }
        if let Some(snapshot) = self.snapshot() {
            self.cached = Some((routes.to_vec(), snapshot));
        }
        Ok(())
    }
}

fn port_spec(start: u16, end: Option<u16>, separator: &str) -> String {
    match end { Some(end) if end != start => format!("{start}{separator}{end}"), _ => start.to_string() }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn counters_not_policies_or_incomplete_tables_are_ignored() {
        let base = "*nat\n:PREROUTING ACCEPT [0:0]\nCOMMIT\n*filter\n:FORWARD DROP [0:0]\nCOMMIT\n";
        assert_eq!(stable_snapshot(base), stable_snapshot(&base.replace("[0:0]", "[10:300]")));
        assert_ne!(stable_snapshot(base), stable_snapshot(&base.replace("DROP", "ACCEPT")));
        assert!(stable_snapshot(base.trim_end_matches("COMMIT\n")).is_none());
    }
    #[test]
    fn ranges_and_tailnet_are_validated() {
        let route = Route { server_id: "one".into(), target_address: "100.64.1.2".into(), ports: vec![
            Port { name: "game".into(), protocol: Protocol::Udp, public_port: 7000,
                public_end_port: Some(7010), target_port: 8000, target_end_port: Some(8010) }] };
        assert!(validate(&[route.clone()], false).is_ok());
        let mut other = route.clone();
        other.server_id = "two".into();
        assert!(validate(&[route.clone(), other.clone()], false).is_err());
        other.ports[0].protocol = Protocol::Tcp;
        assert!(validate(&[route.clone(), other.clone()], false).is_ok());
        other.target_address = "192.168.1.2".into();
        assert!(validate(&[other], false).is_err());
    }
}
