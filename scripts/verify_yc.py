"""Exercise the actual YC manifest renderer with a fake existing VM, without cloud credentials."""
import base64
import gzip
import io
import json
import os
import runpy
import tempfile
from unittest.mock import patch


def render(tunnel):
    sha = "a" * 40
    env = {name: "local-fixture-123456789" for name in (
        "POSTGRES_PASSWORD", "RABBITMQ_PASSWORD", "KEYCLOAK_PASSWORD", "DEMO_CLIENT_SECRET",
        "DEMO_PASSWORD", "YC_IAM_TOKEN", "NOTIFICATIONS_PASSWORD")}
    if tunnel:
        env.update(CF_TUNNEL_TOKEN="fixture", CLOUDSWITCH_WEB_PASSWORD="synthetic-demo-password")
    env.update(SHA=sha, IMAGE_PREFIX="registry.invalid/test")
    vm = dict(name="cloudswitch-demo", id="test", status="RUNNING", labels={"cloudswitch": "k3s"},
              networkInterfaces=[{"primaryV4Address": {"oneToOneNat": {"address": "192.0.2.1"}}}])
    payloads = []

    def request(req, timeout):
        if req.data:
            assert req.full_url.endswith("/test/updateMetadata")
            payloads.append(json.loads(req.data)["upsert"]["cloudswitch-release"])
            result = {"done": True}
        else:
            result = {"instances": [vm]} if "/instances?" in req.full_url else vm
        return io.BytesIO(json.dumps(result).encode())

    with tempfile.NamedTemporaryFile() as output:
        env["GITHUB_ENV"] = output.name
        with patch.dict(os.environ, env, clear=True), patch("urllib.request.urlopen", request):
            runpy.run_path("deploy/k8s/provision.py")
        assert (b"VERIFY_DASHBOARD=true" in output.read()) == tunnel
    release = json.loads(gzip.decompress(base64.b64decode(payloads[0])))
    items = release["manifest"]["items"]
    assert release["sha"] == sha and "__SHA__" not in str(items)
    resources = {(x["kind"], x["metadata"]["name"]): x for x in items}
    assert len(resources) == len(items)
    assert (("Deployment", "dashboard") in resources) == tunnel
    for name in ("api", "worker", "notifications", "prometheus", "jaeger"):
        pod = resources["Deployment", name]["spec"]["template"]
        svc = resources["Service", name]["spec"]
        assert svc["selector"] == pod["metadata"]["labels"]
        if name in ("api", "worker", "notifications"):
            container = pod["spec"]["containers"][0]
            assert container["image"].endswith("-" + name + ":" + sha)
            assert container["readinessProbe"]["httpGet"]["port"] == 80
    for (kind, name), obj in resources.items():
        if kind != "Deployment":
            continue
        spec = obj["spec"]["template"]["spec"]
        for container in spec["containers"] + spec.get("initContainers", []):
            for entry in container.get("env", []):
                ref = entry.get("valueFrom", {}).get("secretKeyRef")
                if ref:
                    assert ref["key"] in resources["Secret", ref["name"]]["data"]


if __name__ == "__main__":
    render(False)
    render(True)
