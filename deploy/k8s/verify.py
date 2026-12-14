import base64
import json
import os
import subprocess
import time
import urllib.request
import urllib.error

sha = os.environ["SHA"]
vm = os.environ["DEPLOY_VM_ID"]
token = os.environ["YC_IAM_TOKEN"]
url = ("https://cloudswitch.vetoshkin.com"
       if os.environ.get("VERIFY_DASHBOARD") == "true" else "http://" + os.environ["DEPLOY_IP"])
instance = "https://compute.api.cloud.yandex.net/compute/v1/instances/" + vm
headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}


def check(path, expected):
    # Keep cloud credentials out of the public HTTP client.
    result = subprocess.run(
        ["curl", "-q", "--silent", "--show-error", "--max-time", "10",
         "--user-agent", "CloudSwitch-Readiness/1.0 (+https://github.com/project-cloud-switch/CloudSwitch)",
         "--write-out", "\n%{http_code}", url + path],
        capture_output=True, timeout=15, check=True,
        env={"PATH": os.environ["PATH"]})
    body, _, status = result.stdout.rpartition(b"\n")
    if status != b"200":
        raise ValueError(f"{path}: HTTP {status.decode()}")
    if body.strip() != expected.encode():
        raise ValueError(f"{path}: unexpected response")


def verify_monitoring():
    if os.environ.get("VERIFY_DASHBOARD") != "true":
        return
    auth = base64.b64encode(("demo:" + os.environ["CLOUDSWITCH_WEB_PASSWORD"]).encode()).decode()
    for path in ("/prometheus/query", "/jaeger/", "/prometheus/api/v1/query?query=up", "/jaeger/api/services", "/kibana/app/discover", "/kibana/api/data_views/data_view/cloudswitch-logs"):
        for signed in (False, True):
            result = subprocess.run(
                ["curl", "-q", "-sS", "--max-time", "10", "-H", "@-",
                 "--user-agent", "CloudSwitch-Readiness/1.0 (+https://github.com/project-cloud-switch/CloudSwitch)", "-w", "\n%header{content-security-policy}\n%{http_code}", url + path],
                input=("Authorization: Basic " + auth + "\n").encode() if signed else b"",
                capture_output=True, timeout=15, check=True, env={"PATH": os.environ["PATH"]})
            body, _, code = result.stdout.rpartition(b"\n")
            body, _, policy = body.rpartition(b"\n")
            if signed and path == "/kibana/app/discover" and code == b"200":
                scripts = next((d.split() for d in policy.split(b";") if d.strip().startswith(b"script-src ")), [])
                if not scripts or b"'unsafe-inline'" in scripts:
                    raise ValueError("Kibana needs strict script-src")
                print("Verified strict Kibana script policy", flush=True)
            if code != (b"200" if signed else b"401"):
                raise ValueError(f"{path}: HTTP {code.decode()} signed={signed}")
            if signed and "/api/" in path:
                json.loads(body)
            elif signed and b"<html" not in body.lower():
                raise ValueError(f"{path}: missing UI")
    print("All monitoring UIs and APIs passed authenticated and anonymous checks", flush=True)


def rollout_complete():
    req = urllib.request.Request(instance + ":serialPortOutput?port=1", headers=headers)
    with urllib.request.urlopen(req, timeout=10) as output:
        data = json.load(output).get("contents", "")
    return "CLOUDSWITCH_ROLLOUT_OK " + sha in data


def cleanup():
    req = urllib.request.Request(instance + "/updateMetadata", headers=headers,
                                 data=json.dumps({"delete": ["cloudswitch-release"]}).encode())
    with urllib.request.urlopen(req, timeout=15):
        print("Metadata cleanup requested", flush=True)


print("Checking deployment at", url, flush=True)
rolled_out = False
deadline = time.monotonic() + 900
while time.monotonic() < deadline:
    try:
        if not rolled_out:
            if not rollout_complete():
                raise ValueError("Waiting for K3s rollout " + sha)
            cleanup()
            rolled_out = True
            print("Confirmed K3s rollout", sha, flush=True)
        check("/release", sha)
        check("/health/ready", "Healthy")
        verify_monitoring()
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as summary:
            summary.write(f"K3s rollout {sha} and API readiness verified: {url}/health/ready\n")
        print("Release and API readiness verified", flush=True)
        break
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print("Readiness probe:", error, flush=True)
    time.sleep(10)
else:
    raise SystemExit("Deployment verification timed out")
