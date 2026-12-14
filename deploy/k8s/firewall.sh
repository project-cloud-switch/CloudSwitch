#!/bin/bash
set -euo pipefail
iface=$(ip -4 route show default | awk 'NR==1 {print $5}')
test -n "$iface"
# Block externally initiated traffic except the demo's HTTP port.
iptables -w -N CLOUDSWITCH-IN 2>/dev/null || true
iptables -w -F CLOUDSWITCH-IN
iptables -w -A CLOUDSWITCH-IN -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN
iptables -w -A CLOUDSWITCH-IN -p udp --sport 67 --dport 68 -j RETURN
iptables -w -A CLOUDSWITCH-IN -p tcp --dport 80 -j RETURN
iptables -w -A CLOUDSWITCH-IN -j DROP
iptables -w -C INPUT -i "$iface" -j CLOUDSWITCH-IN || iptables -w -I INPUT -i "$iface" -j CLOUDSWITCH-IN
# Block metadata from pods before NAT.
for interface in cni0 flannel.1; do
  iptables -w -t raw -C PREROUTING -i "$interface" -d 169.254.169.254 -j DROP || iptables -w -t raw -I PREROUTING -i "$interface" -d 169.254.169.254 -j DROP
done
# Only allow public HTTP forwarding to the demo's hostPort.
iptables -w -N CLOUDSWITCH-FWD 2>/dev/null || true
iptables -w -F CLOUDSWITCH-FWD
iptables -w -A CLOUDSWITCH-FWD -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN
iptables -w -A CLOUDSWITCH-FWD -p tcp -m conntrack --ctorigdstport 80 -j RETURN
iptables -w -A CLOUDSWITCH-FWD -j DROP
iptables -w -C FORWARD -i "$iface" -j CLOUDSWITCH-FWD || iptables -w -I FORWARD -i "$iface" -j CLOUDSWITCH-FWD
