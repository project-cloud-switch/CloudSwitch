"""Validate the local Kubernetes manifest without requiring a cluster."""
import sys
from pathlib import Path

import yaml

REQUIRED_APPS = {"api", "worker", "notifications"}
REQUIRED_STATEFUL = {"postgres", "rabbitmq", "elasticsearch"}
REQUIRED_TELEMETRY = {"jaeger", "prometheus", "kibana", "fluent-bit"}


def verify(path: Path) -> int:
    documents = [document for document in yaml.safe_load_all(path.read_text(encoding="utf-8")) if document]
    if not documents:
        raise ValueError("Kubernetes manifest is empty.")
    names = {(document.get("kind"), document.get("metadata", {}).get("name")) for document in documents}
    if ("Namespace", "cloudswitch") not in names:
        raise ValueError("cloudswitch namespace is missing.")
    for app in REQUIRED_APPS:
        if ("Deployment", app) not in names:
            raise ValueError(f"Required Deployment is missing: {app}")
        if ("Service", app) not in names:
            raise ValueError(f"Required Service is missing: {app}")
    for app in REQUIRED_STATEFUL:
        if ("StatefulSet", app) not in names:
            raise ValueError(f"Required StatefulSet is missing: {app}")
    if ("Job", "migrations") not in names:
        raise ValueError("The one-shot migration Job is missing.")
    for app in REQUIRED_TELEMETRY:
        if not any(kind == "Deployment" and name == app for kind, name in names):
            raise ValueError(f"Required telemetry Deployment is missing: {app}")

    for document in documents:
        kind = document.get("kind")
        if kind not in {"Deployment", "StatefulSet", "Job"}:
            continue
        template = document.get("spec", {}).get("template", {})
        if kind == "Job" and template.get("spec", {}).get("restartPolicy") != "Never":
            raise ValueError("Migration Job must use restartPolicy: Never.")
        pod = template.get("spec", {})
        for container in pod.get("initContainers", []) + pod.get("containers", []):
            for env in container.get("env", []):
                if "password" in env.get("name", "").lower() and "value" in env:
                    raise ValueError(f"Embedded secret value is forbidden: {env['name']}")
            if kind in {"Deployment", "StatefulSet"} and container.get("name") in REQUIRED_APPS:
                if "readinessProbe" not in container or "livenessProbe" not in container:
                    raise ValueError(f"Health probes are missing: {container['name']}")
    return len(documents)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("Usage: verify_kubernetes.py <manifest.yaml>")
    try:
        count = verify(Path(sys.argv[1]))
    except (OSError, ValueError, yaml.YAMLError) as error:
        sys.exit(f"Kubernetes verification failed: {error}")
    print(f"Verified {count} Kubernetes resources; required services, probes and secret references are present.")
