import base64, json, os, subprocess, tempfile, time, urllib.request, urllib.error
def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=")
def request(url, token=None, body=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    # Retry transient failures only for reads and IAM token exchange.
    # Never blindly repeat a registry creation request.
    attempts = 5 if body is None or url.endswith("/iam/v1/tokens") else 1
    for attempt in range(attempts):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, data=body, headers=headers), timeout=15) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            if error.code not in (429, 500, 502, 503, 504) or attempt == attempts - 1:
                raise SystemExit(f"YC API returned HTTP {error.code}") from None
        except (urllib.error.URLError, TimeoutError, ConnectionError):
            if attempt == attempts - 1:
                raise SystemExit("YC API network connection failed after bounded retries") from None
        print(f"Transient YC API failure; retry {attempt + 1}/{attempts - 1}", flush=True)
        time.sleep(min(2 ** (attempt + 1), 10))
key = json.loads(os.environ.pop("YC_KEY"))
iam_url = "https://iam.api.cloud.yandex.net/iam/v1/tokens"
now = int(time.time())
header = {"typ":"JWT","alg":"PS256","kid":key["id"]}
claims = {"iss":key["service_account_id"],"aud":iam_url,"iat":now,"exp":now+300}
payload = b".".join(b64(json.dumps(x).encode()) for x in (header,claims))
with tempfile.NamedTemporaryFile() as pem:
    private = key["private_key"]
    pem.write(private[private.index("-----BEGIN"):].encode())
    pem.flush()
    signature = subprocess.run(["openssl","dgst","-sha256","-sign",pem.name,"-sigopt","rsa_padding_mode:pss","-sigopt","rsa_pss_saltlen:digest"],input=payload,stdout=subprocess.PIPE,check=True).stdout
jwt = (payload + b"." + b64(signature)).decode()
token = request(iam_url,body=json.dumps({"jwt":jwt}).encode())["iamToken"]
import hashlib, hmac
from pathlib import Path
folder = "b1g7eopkcj7jdc6nn87k"
cr = "https://container-registry.api.cloud.yandex.net/container-registry/v1"
regs = request(cr+"/registries?folderId="+folder,token).get("registries",[])
match = [r for r in regs if r["name"]=="cloudswitch-demo"]
if match:
    registry = match[0]["id"]
else:
    op = request(cr+"/registries",token,json.dumps({"folderId":folder,"name":"cloudswitch-demo"}).encode())
    for _ in range(30):
        if op.get("done"):
            break
        time.sleep(2)
        op = request("https://operation.api.cloud.yandex.net/operations/"+op["id"],token)
    if not op.get("done") or op.get("error"):
        raise SystemExit("Registry creation failed: "+str(op.get("error",{}).get("code")))
    registry = op["response"]["id"]
print("Registry:",registry)
with open(os.environ["GITHUB_ENV"],"a") as out:
    out.write("REGISTRY="+registry+"\n")
    out.write("IMAGE_PREFIX=cr.yandex/"+registry+"/cloudswitch\n")
    out.write("YC_RUNTIME_SA="+key["service_account_id"]+"\n")
    # Stable demo credentials, independent of commits; never place the authorized key on the VM.
    for name in ("POSTGRES_PASSWORD","RABBITMQ_PASSWORD","KEYCLOAK_PASSWORD","DEMO_CLIENT_SECRET","DEMO_PASSWORD"):
        value = hmac.new(key["private_key"].encode(),("cloudswitch-coi-demo-v1:"+name).encode(),hashlib.sha256).hexdigest()
        print("::add-mask::"+value)
        out.write(name+"="+value+"\n")
print("::add-mask::"+token)
with open(os.environ["GITHUB_ENV"],"a") as out:
    out.write("YC_IAM_TOKEN="+token+"\n")
