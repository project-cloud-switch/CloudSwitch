"""Tunnel-only demo gateway. The application API remains JWT-authenticated."""
import base64
import hmac
import http.client
import json
import os
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path("/dashboard")
ORIGIN = "https://cloudswitch.vetoshkin.com"
API = "http://api:80"
TOKEN_URL = "http://keycloak:8080/realms/cloudswitch/protocol/openid-connect/token"
PASSWORD = os.environ["DASHBOARD_PASSWORD"]
SECRET = os.environ["DEMO_CLIENT_SECRET"]
RELEASE = os.environ["RELEASE"]
LOCK = threading.Lock()
TOKEN = None
EXPIRES = 0
FAILURES = {}

def token():
    global TOKEN, EXPIRES
    with LOCK:
        if TOKEN and time.monotonic() < EXPIRES:
            return TOKEN
        body = urllib.parse.urlencode({"grant_type":"client_credentials","client_id":"cloudswitch-dev","client_secret":SECRET}).encode()
        request = urllib.request.Request(TOKEN_URL, data=body, headers={"Content-Type":"application/x-www-form-urlencoded"})
        with urllib.request.urlopen(request, timeout=6) as response:
            result = json.load(response)
        TOKEN = result["access_token"]
        EXPIRES = time.monotonic() + max(0,int(result.get("expires_in",30))-10)
        return TOKEN

class Handler(BaseHTTPRequestHandler):
    def setup(self):
        super().setup()
        self.connection.settimeout(15)

    def reply(self,status,body,content_type="application/json; charset=utf-8", *, kibana_csp=None):
        if not isinstance(body,bytes):
            body=json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type",content_type)
        self.send_header("Cache-Control","no-store")
        self.send_header("X-Content-Type-Options","nosniff")
        self.send_header("Referrer-Policy","no-referrer")
        if kibana_csp is not None:
            # Kibana checks that untrusted inline scripts cannot execute.
            self.send_header("Content-Security-Policy", kibana_csp)
            self.send_header("X-Frame-Options", "DENY")
        elif getattr(self, "monitoring", False):
            if status == 401:
                self.send_header("WWW-Authenticate", 'Basic realm="CloudSwitch monitoring", charset="UTF-8"')
            self.send_header("Content-Security-Policy", "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; frame-ancestors 'none'; base-uri 'self'")
        else:
            self.send_header("Content-Security-Policy","default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'")
        self.send_header("Content-Length",str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def authorized(self):
        ip=self.headers.get("CF-Connecting-IP","unknown")
        now=time.monotonic()
        with LOCK:
            if len(FAILURES)>1024:
                FAILURES.clear()
            start,count=FAILURES.get(ip,(now,0))
            if now-start>60:
                start,count=now,0
            if count>=10:
                self.reply(429,{"error":"Too many attempts. Try again later."})
                return False
        try:
            scheme,value=self.headers.get("Authorization","").split(" ",1)
            raw=base64.b64decode(value,validate=True)
            valid=scheme.lower()=="basic" and hmac.compare_digest(raw,("demo:"+PASSWORD).encode())
        except (ValueError,TypeError):
            valid=False
        if not valid:
            if self.headers.get("Authorization"):
                with LOCK:
                    FAILURES[ip]=(start,count+1)
            self.reply(401,{"error":"Authentication required"})
        return valid

    def proxy(self,path,body=None,authenticated=False):
        headers={"Accept":"application/json, text/plain"}
        try:
            if authenticated:
                headers["Authorization"]="Bearer "+token()
            if body is not None:
                headers["Content-Type"]="application/json"
            request=urllib.request.Request(API+path,data=body,headers=headers)
            with urllib.request.urlopen(request,timeout=12) as result:
                self.reply(result.status,result.read(1024*1024),result.headers.get("Content-Type","application/json"))
        except urllib.error.HTTPError as error:
            if authenticated and error.code==401:
                self.reply(503,{"error":"Backend authentication unavailable"})
            else:
                self.reply(error.code,error.read(65536),error.headers.get("Content-Type","application/json"))
        except Exception:
            self.reply(503,{"error":"CloudSwitch API unavailable"})

    def monitor(self):
        path = self.path.partition("?")[0]
        prefix = path.split("/", 2)[1]
        targets = {"kibana": ("kibana", 5601), "prometheus": ("prometheus", 9090), "jaeger": ("jaeger", 16686)}
        if prefix not in targets:
            return False
        self.monitoring = True
        if not self.authorized():
            return True
        kibana = prefix == "kibana"
        if kibana and path in ("/kibana", "/kibana/"):
            self.send_response(302)
            self.send_header("Location", "/kibana/app/discover")
            self.end_headers()
            return True
        if path in ("/prometheus", "/jaeger", "/prometheus/"):
            self.send_response(302)
            self.send_header("Location", "/prometheus/query" if prefix == "prometheus" else "/jaeger/")
            self.end_headers()
            return True
        if kibana and self.command == "POST":
            if self.headers.get("Origin") != ORIGIN or not path.startswith(("/kibana/internal/", "/kibana/api/")):
                self.reply(403, {"error":"Invalid request"})
                return True
        elif self.command == "POST":
            if (path not in ("/prometheus/api/v1/query", "/prometheus/api/v1/query_range",
                             "/prometheus/api/v1/series", "/prometheus/api/v1/labels")
                    or self.headers.get("Origin") != ORIGIN
                    or self.headers.get_content_type() != "application/x-www-form-urlencoded"):
                self.reply(403, {"error": "Only same-origin queries are allowed"})
                return True
        connection = http.client.HTTPConnection(*targets[prefix], timeout=20)
        try:
            headers = {"Accept": self.headers.get("Accept", "*/*")}
            if kibana:
                for key in ("kbn-xsrf", "kbn-version", "elastic-api-version", "x-elastic-internal-origin", "kbn-system-request", "kbn-context", "kbn-build-number"):
                    if key in self.headers:
                        headers[key] = self.headers[key]
            body = None
            if self.command == "POST":
                size = int(self.headers.get("Content-Length", "0"))
                if not 0 <= size <= 2097152:
                    raise ValueError()
                body = self.rfile.read(size)
                headers["Content-Type"] = self.headers.get_content_type()
            connection.request(self.command, self.path, body, headers)
            result = connection.getresponse()
            data = result.read(16 * 1024 * 1024 + 1)
            location = result.getheader("Location", "")
            if kibana and 300 <= result.status < 400 and location.startswith("/kibana/"):
                self.send_response(result.status)
                self.send_header("Location", location)
                self.end_headers()
                return True
            if len(data) > 16 * 1024 * 1024 or 300 <= result.status < 400:
                raise ValueError()
            policy = None
            if kibana:
                policy = result.getheader("Content-Security-Policy") or "script-src 'self'; frame-ancestors 'none'"
            self.reply(result.status, data, result.getheader("Content-Type", "application/octet-stream"),
                       kibana_csp=policy)
        except (ValueError, OSError, http.client.HTTPException):
            self.reply(502, {"error": "Monitoring upstream unavailable"})
        finally:
            connection.close()
        return True

    def do_GET(self):
        if self.monitor():
            return
        if self.path=="/dashboard/status":
            self.reply(200,{"enabled":True})
        elif self.path=="/release":
            self.reply(200,RELEASE.encode(),"text/plain")
        elif self.path in ("/health/live","/health/ready","/openapi/v1.json"):
            self.proxy(self.path)
        elif self.path=="/api/v1/deployments":
            if self.authorized():
                self.proxy("/api/v1/deployments?offset=0&limit=50",authenticated=True)
        elif self.path in ("/","/style.css","/app.js"):
            filename,mime={"/":("index.html","text/html; charset=utf-8"),"/style.css":("style.css","text/css; charset=utf-8"),"/app.js":("app.js","text/javascript; charset=utf-8")}[self.path]
            self.reply(200,(ROOT/filename).read_bytes(),mime)
        else:
            self.reply(404,{"error":"Not found"})

    def do_POST(self):
        if self.monitor():
            return
        if self.path!="/api/v1/deployments":
            self.reply(404,{"error":"Not found"})
            return
        if self.headers.get("Origin")!=ORIGIN:
            self.reply(403,{"error":"Invalid origin"})
            return
        if not self.authorized():
            return
        try:
            size=int(self.headers.get("Content-Length","0"))
            if not 0<size<=32768 or self.headers.get("Content-Type","").split(";")[0]!="application/json":
                raise ValueError()
            body=self.rfile.read(size)
            definition=json.loads(body)["definition"]
            if definition["traffic"]["driver"]!="simulation" or definition.get("recovery",{}).get("mode","NotifyOnly")!="NotifyOnly":
                self.reply(400,{"error":"The demo permits simulation and NotifyOnly recovery only"})
                return
        except (ValueError,TypeError,KeyError,AttributeError):
            self.reply(400,{"error":"Invalid deployment payload"})
            return
        self.proxy(self.path,body=body,authenticated=True)

    def log_message(self,format,*args):
        pass

if __name__=="__main__":
    if len(PASSWORD)<16:
        raise SystemExit("Configure a demo password of at least 16 characters")
    ThreadingHTTPServer(("127.0.0.1",8080),Handler).serve_forever()
