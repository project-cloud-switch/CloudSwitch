import json, os, time, urllib.request, urllib.error
sha=os.environ["SHA"]
ip=os.environ["DEPLOY_IP"]
vm=os.environ["DEPLOY_VM_ID"]
token=os.environ["YC_IAM_TOKEN"]
url = ("https://cloudswitch.vetoshkin.com"
       if os.environ.get("VERIFY_DASHBOARD") == "true" else "http://" + ip)
print("Checking deployment at", url, flush=True)
serial="https://compute.api.cloud.yandex.net/compute/v1/instances/"+vm+":serialPortOutput?port=1"
last=""
last_probe=""
probe="release"
for i in range(120):
    try:
        probe="release"
        with urllib.request.urlopen(url+"/release",timeout=5) as response:
            current=response.read(100).decode().strip()
        if current!=sha:
            raise ValueError("release mismatch")
        if current==sha:
            probe="health/ready"
            with urllib.request.urlopen(url+"/health/ready",timeout=5) as response:
                if response.status==200:
                    probe="serial rollout marker"
                    req=urllib.request.Request(serial,headers={"Authorization":"Bearer "+token})
                    with urllib.request.urlopen(req,timeout=10) as output:
                        data=json.load(output).get("contents","")
                    if "CLOUDSWITCH_ROLLOUT_OK "+sha in data:
                        print("K3s deployments rolled out and HTTP readiness passed:",url,flush=True)
                        with open(os.environ["GITHUB_STEP_SUMMARY"],"a") as f:
                            f.write("K3s rollouts and API readiness verified: "+url+"/health/ready\n")
                        # Remove deployment credentials from VM metadata after the node has consumed them.
                        # The node retains Kubernetes Secrets; the IAM pull token expires normally.
                        req=urllib.request.Request("https://compute.api.cloud.yandex.net/compute/v1/instances/"+vm+"/updateMetadata",data=json.dumps({"delete":["cloudswitch-release"]}).encode(),headers={"Authorization":"Bearer "+token,"Content-Type":"application/json"})
                        try:
                            with urllib.request.urlopen(req,timeout=15) as result:
                                print("Metadata cleanup requested",flush=True)
                        except Exception:
                            print("Warning: metadata cleanup not confirmed",flush=True)
                        break
                    else:
                        raise ValueError("rollout marker missing")
    except Exception as error:
        detail = ("HTTP "+str(error.code)) if isinstance(error,urllib.error.HTTPError) else str(error) if isinstance(error,(ValueError,urllib.error.URLError)) else type(error).__name__
        state = probe+": "+detail
        if state!=last_probe or i%6==0:
            print("Readiness probe:",state,flush=True)
            last_probe=state
    if i%6==0:
        try:
            req=urllib.request.Request(serial,headers={"Authorization":"Bearer "+token})
            with urllib.request.urlopen(req,timeout=10) as output:
                data=json.load(output).get("contents","")
            markers=[line for line in data.splitlines() if line.startswith("CLOUDSWITCH_")]
            state=markers[-1] if markers else "waiting for bootstrap"
            if state!=last:
                print("Node status:",state,flush=True)
                last=state
        except Exception:
            pass
    time.sleep(10)
else:
    raise SystemExit("Node rollout/readiness not confirmed; last probe: "+(last_probe or "unknown")+"; inspect serial output and resource pressure")
