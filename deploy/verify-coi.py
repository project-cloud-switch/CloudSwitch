import json, os, time, urllib.request, urllib.parse
token = os.environ["YC_IAM_TOKEN"]
url = "https://compute.api.cloud.yandex.net/compute/v1/instances?folderId=b1g7eopkcj7jdc6nn87k&filter="+urllib.parse.quote('name="cloudswitch-demo"')
req = urllib.request.Request(url,headers={"Authorization":"Bearer "+token})
with urllib.request.urlopen(req,timeout=20) as response:
    instances = json.load(response)["instances"]
vm = next(v for v in instances if v["name"]=="cloudswitch-demo")
ip = vm["networkInterfaces"][0]["primaryV4Address"]["oneToOneNat"]["address"]
url = "http://"+ip
print("Deployment URL:",url,flush=True)
for attempt in range(60):
    try:
        with urllib.request.urlopen(url+"/health/ready",timeout=5) as response:
            if response.status == 200:
                print("Readiness confirmed:",response.read(100).decode())
                with open(os.environ["GITHUB_STEP_SUMMARY"],"a") as out:
                    out.write("CloudSwitch readiness verified: "+url+"/health/ready\n")
                break
    except Exception:
        pass
    time.sleep(5)
else:
    raise SystemExit("VM provisioned, but application readiness not confirmed.")
