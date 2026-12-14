#!/usr/bin/env bash
set -euo pipefail
for attempt in {1..36}; do
  curl -fsS http://127.0.0.1:5080/health/ready >/dev/null
  if curl -fsS http://127.0.0.1:5601/api/status >/dev/null 2>&1 &&
     curl -fsS http://127.0.0.1:9200/cloudswitch-logs/_count 2>/dev/null |
       python3 -c 'import json,sys; sys.exit(json.load(sys.stdin)["count"] == 0)'; then
    echo "Kibana available and CloudSwitch log index populated"
    exit 0
  fi
  sleep 5
done
docker compose logs --tail 15 fluent-bit
exit 1
