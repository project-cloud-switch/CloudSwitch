#!/bin/bash
set -euo pipefail
umask 077
systemctl daemon-reload
systemctl enable --now cloudswitch-firewall.service
# No SSH or Kubernetes control-plane port is published.
systemctl disable --now ssh.service ssh.socket 2>/dev/null || true
mkdir -p /etc/rancher/k3s
cat >/etc/rancher/k3s/config.yaml <<'EOF'
disable:
  - traefik
  - servicelb
  - metrics-server
secrets-encryption: true
write-kubeconfig-mode: "0600"
kubelet-arg:
  - "image-gc-high-threshold=75"
  - "image-gc-low-threshold=60"
EOF
# Install a known K3s version from the upstream release.
curl -fsSL --retry 5 --retry-all-errors --max-time 120 https://get.k3s.io -o /tmp/install-k3s.sh
INSTALL_K3S_VERSION='v1.34.3+k3s1' sh /tmp/install-k3s.sh
rm -f /tmp/install-k3s.sh
systemctl enable --now cloudswitch-release.timer
echo CLOUDSWITCH_K3S_BOOTSTRAPPED >/dev/ttyS0
