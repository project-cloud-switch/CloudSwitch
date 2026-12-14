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
         "--write-out", "\\n%{http_code}", url + path],
        capture_output=True, timeout=15, check=True,
        env={"PATH": os.environ["PATH"]})
    body, _, status = result.stdout.rpartition(b"\n")
    if status != b"200":
        raise ValueError(f"{path}: HTTP {status.decode()}")
    if body.strip() != expected.encode():
        raise ValueError(f"{path}: unexpected response")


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
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as summary:
            summary.write(f"K3s rollout {sha} and API readiness verified: {url}/health/ready\n")
        print("Release and API readiness verified", flush=True)
        break
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print("Readiness probe:", error, flush=True)
    time.sleep(10)
else:
    raise SystemExit("Deployment verification timed out")
