"""Local Compose only. Run a simulated job and observe authenticated SignalR delivery."""
import json
import time
import uuid
from urllib import request, parse, error

api = "http://127.0.0.1:5080/api/v1"
hub = "http://127.0.0.1:5081/hubs/updates"
token_url = "http://127.0.0.1:8080/realms/cloudswitch/protocol/openid-connect/token"
form = parse.urlencode(dict(grant_type="client_credentials", client_id="cloudswitch-dev",
                            client_secret="cloudswitch-dev-secret")).encode()
with request.urlopen(token_url, form, timeout=15) as result:
    token = json.load(result)["access_token"]


def call(url, data=None, method=None, headers=None):
    opts = {"Authorization": "Bearer " + token, **(headers or {})}
    if isinstance(data, dict):
        data = json.dumps(data).encode()
        opts["Content-Type"] = "application/json"
    req = request.Request(url, data=data, method=method, headers=opts)
    try:
        with request.urlopen(req, timeout=40) as response:
            if "application/json" in response.headers.get("Content-Type", ""):
                return json.load(response)
            return response.read().decode()
    except error.HTTPError as exc:
        print(exc.code, exc.read(800).decode())
        raise


def identity(value, field):
    return value.get("id") or value[field]


deployment = json.loads('{"name":"demo","definition":{"environment":"development","sourceProvider":"yandex","sourceEndpoint":"https://app.example.test","sourceResource":{"type":"compute-instance","folderId":"b1g00000000000000000","resourceId":"fhm00000000000000000"},"application":{"image":"nginx@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","port":80,"cpuMillicores":500,"memoryMegabytes":256,"settings":{"LOG_LEVEL":"info"},"secretReferences":{}},"healthCheck":{"path":"/health","intervalSeconds":10,"timeoutSeconds":3,"failureThreshold":3,"recoveryThreshold":2},"traffic":{"driver":"simulation","recordName":"app.example.test"},"monitoringEnabled":false}}')
deployment["name"] = "smoke-" + uuid.uuid4().hex[:12]
dep_id = identity(call(api + "/deployments", deployment), "deploymentId")
base = api + "/deployments/" + dep_id
target = json.loads('{"provider":"local","moduleId":"local-stateless-v1","inputs":{"region":"local"},"secretReferences":{}}')
target_id = identity(call(base + "/targets", target), "targetConfigurationId")
details = call(hub + "/negotiate?negotiateVersion=1", b"")
connection = hub + "?id=" + parse.quote(details["connectionToken"], safe="")
call(connection)
try:
    call(connection, b'{"protocol":"json","version":1}\x1e')
    assert call(connection).startswith("{}")
    headers = {"Idempotency-Key": uuid.uuid4().hex}
    body = {"targetConfigurationId": target_id}
    job = identity(call(base + "/jobs", body, headers=headers), "jobId")
    assert identity(call(base + "/jobs", body, headers=headers), "jobId") == job
    deadline = time.monotonic() + 75
    while time.monotonic() < deadline:
        for record in call(connection).split("\x1e"):
            if not record:
                continue
            message = json.loads(record)
            if message.get("type") == 7:
                raise RuntimeError(message.get("error", "Hub closed"))
            if message.get("target") != "notification":
                continue
            update = message["arguments"][0]
            if update.get("jobId") != job:
                continue
            print("SignalR", job, update["sequence"], update["status"], update.get("traceParent"), flush=True)
            if update["status"] == "Succeeded":
                assert update.get("traceParent")
                persisted = call(api + "/jobs/" + job)
                assert persisted["status"] == "Succeeded", persisted["status"]
                trace = update["traceParent"].split("-")[1]
                for attempt in range(20):
                    time.sleep(2)
                    try:
                        with request.urlopen("http://127.0.0.1:16686/api/traces/" + trace, timeout=5) as response:
                            data = json.load(response)["data"][0]
                        spans = data["spans"]
                        operations = {s["operationName"] for s in spans}
                        services = {p["serviceName"] for p in data["processes"].values()}
                        db_services = {
                            data["processes"][s["processID"]]["serviceName"] for s in spans
                            if any(t["key"] in ("db.system", "db.system.name") and
                                   t["value"] == "postgresql" for t in s["tags"])
                        }
                        required = {"DeploymentRequested.Publish", "Worker.Migration", "SignalR.notification"}
                        if attempt in (0, 10, 19):
                            print("Trace services", sorted(services), "DB callers", sorted(db_services),
                                  "missing operations", sorted(required - operations))
                        if (required <= operations and "CloudSwitch.Worker" in db_services
                                and {"CloudSwitch.Api", "CloudSwitch.Worker", "CloudSwitch.Notifications"} <= services):
                            print("Jaeger confirmed API, Worker, PostgreSQL and SignalR in one trace", trace)
                            raise SystemExit(0)
                    except (error.HTTPError, IndexError):
                        continue
                raise TimeoutError("Incomplete migration trace in Jaeger")
            if update["status"] == "Failed":
                raise RuntimeError(update.get("errorCode"))
    raise TimeoutError("No successful SignalR result")
finally:
    try:
        call(connection, method="DELETE")
    except error.HTTPError as exc:
        if exc.code != 404:
            raise
