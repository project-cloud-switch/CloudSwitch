#!/bin/bash
set -euo pipefail
umask 077
mkdir -p /var/lib/cloudswitch
work=$(mktemp -d /var/lib/cloudswitch/release.XXXXXX)
trap 'rm -rf "$work"' EXIT
curl -fsS --connect-timeout 5 --max-time 15 -H 'Metadata-Flavor: Google' http://169.254.169.254/computeMetadata/v1/instance/attributes/cloudswitch-release > "$work/payload" || exit 0
python3 - "$work" <<'PY'
import base64, gzip, json, pathlib, re, sys
work = pathlib.Path(sys.argv[1])
payload = json.loads(gzip.decompress(base64.b64decode((work/"payload").read_bytes())))
sha = payload["sha"]
assert re.fullmatch(r"[0-9a-f]{40}", sha)
(work/"sha").write_text(sha)
(work/"manifest.json").write_text(json.dumps(payload["manifest"]))
PY
sha=$(cat "$work/sha")
digest=$(sha256sum "$work/payload" | cut -d ' ' -f1)
test "$(cat /var/lib/cloudswitch/applied 2>/dev/null || true)" != "$digest" || exit 0
k3s kubectl create namespace cloudswitch --dry-run=client -o yaml | k3s kubectl apply -f -
# Apply directly from the manifest; do not emit secret values to serial logs.
if ! k3s kubectl apply --server-side -f "$work/manifest.json" >/dev/null 2>"$work/apply-error"; then
  echo "CLOUDSWITCH_APPLY_FAILED $sha" >/dev/ttyS0
  exit 1
fi
for app in postgres rabbitmq keycloak api worker notifications prometheus jaeger demo; do
  if ! k3s kubectl -n cloudswitch rollout status deployment/"$app" --timeout=360s >/dev/null 2>&1; then
    echo "CLOUDSWITCH_ROLLOUT_FAILED $sha $app" >/dev/ttyS0
    k3s kubectl -n cloudswitch get pods -o wide >/dev/ttyS0
    exit 1
  fi
done
printf '%s' "$digest" >/var/lib/cloudswitch/applied
echo "CLOUDSWITCH_ROLLOUT_OK $sha" >/dev/ttyS0
