#!/usr/bin/env bash
set -euo pipefail
for port in 5080 5081 5082; do
  for endpoint in health/live health/ready metrics; do
    curl -fsS --max-time 10 "http://127.0.0.1:$port/$endpoint" -o /dev/null
  done
done
curl -fsS http://127.0.0.1:8080/realms/cloudswitch/.well-known/openid-configuration -o /dev/null
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST 'http://127.0.0.1:5081/hubs/updates/negotiate?negotiateVersion=1')" = 401
for attempt in {1..15}; do
  if curl -fsSG http://127.0.0.1:9090/api/v1/query --data-urlencode 'query=count(up == 1)' |
    python3 -c 'import json,sys; sys.exit(not any(float(x["value"][1]) >= 3 for x in json.load(sys.stdin)["data"]["result"]))'; then
    exit 0
  fi
  sleep 3
done
exit 1
