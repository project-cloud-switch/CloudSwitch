import base64, gzip, json, os, pathlib, time, urllib.error, urllib.parse, urllib.request
from pathlib import Path
TOKEN = os.environ["YC_IAM_TOKEN"]
FOLDER = "b1g7eopkcj7jdc6nn87k"
SUBNET = "fl89fuh904ocitb7dq2s"
NAME = "cloudswitch-demo"
COMPUTE = "https://compute.api.cloud.yandex.net/compute/v1"
SHA = os.environ["SHA"]
def call(url, body=None, method=None):
    data = None if body is None else json.dumps(body).encode()
    for attempt in range(5 if body is None else 1):
        try:
            req = urllib.request.Request(url, data=data, method=method, headers={"Authorization":"Bearer "+TOKEN,"Content-Type":"application/json"})
            with urllib.request.urlopen(req,timeout=30) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            if error.code not in (429,500,502,503,504) or attempt == (4 if body is None else 0):
                try:
                    message=json.loads(error.read()).get("message","")
                    # Only print known quota/validation errors from the provider, never request bodies.
                    if method=="PATCH" or "quota" in message.lower() or "limit" in message.lower() or "disk size" in message.lower():
                        print("YC resource constraint:",message[:500],flush=True)
                except Exception:
                    pass
                raise SystemExit("YC API HTTP "+str(error.code)) from None
        except (urllib.error.URLError,TimeoutError,ConnectionError):
            if body is not None or attempt==4:
                raise SystemExit("YC connectivity error; inspect resources before retrying writes") from None
        time.sleep(2+attempt*2)
def wait(op):
    for _ in range(120):
        if op.get("done"):
            if op.get("error"):
                msg=op["error"].get("message","")
                if "quota" in msg.lower() or "limit" in msg.lower() or "disk size" in msg.lower():
                    print("YC resource constraint:",msg[:500],flush=True)
                raise SystemExit("YC operation failed, code "+str(op["error"].get("code")))
            return op.get("response",{})
        time.sleep(3)
        op=call("https://operation.api.cloud.yandex.net/operations/"+op["id"])
    raise SystemExit("YC operation still pending; inspect instance before retry")
def resource(kind, name, **extra):
    return {"apiVersion":"v1","kind":kind,"metadata":{"name":name,"namespace":"cloudswitch"},**extra}
def encode(s):
    return base64.b64encode(s.encode()).decode()
manifest=json.loads(Path("deploy/k8s/workloads.json").read_text().replace("__IMAGE_PREFIX__",os.environ["IMAGE_PREFIX"]).replace("__SHA__",SHA))
permissions = Path("src/CloudSwitch.Persistence/DatabasePermissions.sql").read_text()
login = Path("docker/postgres/notifications-login.sql").read_text()
manifest["items"].append(resource("ConfigMap", "db-grants", data={
    "permissions.sql": permissions, "login.sql": login
}))
config=resource("Secret","cloudswitch-config",type="Opaque",data={name:encode(os.environ[name]) for name in ("POSTGRES_PASSWORD","RABBITMQ_PASSWORD","KEYCLOAK_PASSWORD","NOTIFICATIONS_PASSWORD","DEMO_CLIENT_SECRET","DEMO_PASSWORD")})
dockerconfig={"auths":{"cr.yandex":{"auth":encode("iam:"+TOKEN)}}}
pull=resource("Secret","yc-registry",type="kubernetes.io/dockerconfigjson",data={".dockerconfigjson":encode(json.dumps(dockerconfig))})
assets={name:(Path("deploy/frontend")/name).read_text() for name in ("index.html","style.css","app.js","gateway.py")}
manifest["items"].extend(json.loads(Path("deploy/k8s/logging.json").read_text()))
manifest["items"]=[config,pull,resource("ConfigMap","dashboard",data=assets)]+manifest["items"]
tunnel=os.environ.get("CF_TUNNEL_TOKEN","")
password=os.environ.get("CLOUDSWITCH_WEB_PASSWORD","")
if bool(tunnel)!=bool(password):
    raise SystemExit("Set both dashboard secrets, or neither")
if tunnel and password:
    if len(password)<16:
        raise SystemExit("Dashboard password must be at least 16 characters")
    manifest["items"].append(resource("Secret","dashboard-secrets",type="Opaque",data={"password":encode(password),"tunnel-token":encode(tunnel)}))
    manifest["items"].append(json.loads(Path("deploy/k8s/dashboard.json").read_text().replace("__SHA__",SHA)))
    with open(os.environ["GITHUB_ENV"], "a") as env:
        env.write("VERIFY_DASHBOARD=true\n")
    print("Secure dashboard workloads included",flush=True)
else:
    print("Dashboard static preview only; tunnel and password not configured",flush=True)
payload=base64.b64encode(gzip.compress(json.dumps({"sha":SHA,"manifest":manifest}).encode())).decode()
query=urllib.parse.urlencode({"folderId":FOLDER,"filter":'name="'+NAME+'"'})
matches=[v for v in call(COMPUTE+"/instances?"+query).get("instances",[]) if v["name"]==NAME]
if len(matches)>1:
    raise SystemExit("Ambiguous deployment instance; refusing to create or update")
if matches:
    vm=matches[0]
    if vm.get("labels",{}).get("cloudswitch")!="k3s":
        raise SystemExit("Existing instance is not tagged as this K3s deployment; refusing to replace it")
    if vm.get("status") == "STOPPED" and os.getenv("RESIZE_DEMO") == "true":
        wait(call(COMPUTE+"/instances/"+vm["id"]+":start", {}))
        vm=call(COMPUTE+"/instances/"+vm["id"])
    if vm.get("status")!="RUNNING":
        raise SystemExit("K3s instance is not running; inspect it before changes")
    endpoint = COMPUTE + "/instances/" + vm["id"]
    resources = vm.get("resources", {})
    if int(resources.get("memory", 0)) == 4 * 1024**3 and os.getenv("RESIZE_DEMO") == "true":
        if int(resources["cores"]) != 2 or int(resources["coreFraction"]) != 20:
            raise SystemExit("Unexpected VM configuration")
        print("Resizing demo VM to 8 GiB", flush=True)
        wait(call(endpoint + ":stop", {}))
        try:
            for mask in ("resourcesSpec", "resourcesSpec.memory", "resources_spec.memory"):
                print("Updating RAM using", mask, flush=True)
                try:
                    op = call(endpoint, {"updateMask":mask, "resourcesSpec":{
                        "cores":"2", "coreFraction":"20", "memory":str(8 * 1024**3)}}, method="PATCH")
                except SystemExit as error:
                    if str(error) != "YC API HTTP 400":
                        raise
                    continue
                wait(op)
                if int(call(endpoint)["resources"]["memory"]) == 8 * 1024**3:
                    break
        finally:
            wait(call(endpoint + ":start", {}))
        if int(call(endpoint)["resources"]["memory"]) != 8 * 1024**3:
            raise SystemExit("Resize not confirmed")
        print("8 GiB VM running", flush=True)
    wait(call(COMPUTE+"/instances/"+vm["id"]+"/updateMetadata",{"upsert":{"cloudswitch-release":payload}}))
    print("Updated release on existing VM",vm["id"],flush=True)
else:
    # Build cloud-init from checked-in scripts; no permanent cloud key or runtime service account.
    files={"firewall.sh":("/usr/local/sbin/cloudswitch-firewall","0755"),"release.sh":("/usr/local/sbin/cloudswitch-release","0755"),"bootstrap.sh":("/usr/local/sbin/cloudswitch-bootstrap","0755"),"cloudswitch-firewall.service":("/etc/systemd/system/cloudswitch-firewall.service","0644"),"cloudswitch-release.service":("/etc/systemd/system/cloudswitch-release.service","0644"),"cloudswitch-release.timer":("/etc/systemd/system/cloudswitch-release.timer","0644")}
    user_data=["#cloud-config","ssh_pwauth: false","disable_root: true","write_files:"]
    for filename,(path,perm) in files.items():
        content=base64.b64encode((Path("deploy/k8s")/filename).read_bytes()).decode()
        user_data += ["  - path: "+path,"    owner: root:root","    permissions: '"+perm+"'","    encoding: b64","    content: "+content]
    user_data += ["runcmd:","  - [/usr/local/sbin/cloudswitch-bootstrap]"]
    vm=wait(call(COMPUTE+"/instances",{"folderId":FOLDER,"name":NAME,"labels":{"cloudswitch":"k3s"},"zoneId":"ru-central1-d","platformId":"standard-v3","resourcesSpec":{"memory":str(4*1024**3),"cores":"2","coreFraction":"20"},"bootDiskSpec":{"autoDelete":True,"diskSpec":{"typeId":"network-ssd","size":str(10*1024**3),"imageId":"fd8sk5k6dbp7on9ih7a8"}},"networkInterfaceSpecs":[{"subnetId":SUBNET,"primaryV4AddressSpec":{"oneToOneNatSpec":{"ipVersion":"IPV4"}}}],"metadata":{"user-data":"\n".join(user_data)+"\n","enable-oslogin":"false","cloudswitch-release":payload}}))
    print("Created K3s node:",vm.get("id"),flush=True)
if not vm.get("id"):
    raise SystemExit("Instance ID missing")
vm=call(COMPUTE+"/instances/"+vm["id"])
ip=vm["networkInterfaces"][0]["primaryV4Address"]["oneToOneNat"]["address"]
print("Deployment URL: http://"+ip,flush=True)
with open(os.environ["GITHUB_ENV"],"a") as f:
    f.write("DEPLOY_IP="+ip+"\nDEPLOY_VM_ID="+vm["id"]+"\n")
