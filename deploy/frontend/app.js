"use strict";
const $=id=>document.getElementById(id);
let auth=null, deployments=[], loaded=false;
const date=new Intl.DateTimeFormat(undefined,{dateStyle:"medium",timeStyle:"short"});
const cell=(row,value)=>{const td=document.createElement("td");td.textContent=value??"—";row.append(td);return td;};
async function request(path,options={}){
  const headers={Accept:"application/json",...(options.headers||{})};
  if(options.authenticated&&auth)headers.Authorization=auth;
  const res=await fetch(path,{...options,headers,cache:"no-store",signal:AbortSignal.timeout(20000)});
  if(!res.ok){
    let msg="HTTP "+res.status;
    try{const p=await res.json();const errors=Object.values(p.errors||{}).flat();msg=errors.length?errors.join(" "):p.detail||p.title||p.error||msg;}catch{}
    const error=new Error(msg);error.status=res.status;throw error;
  }
  return res;
}
function render(){
  const q=$("search").value.trim().toLowerCase();
  const filtered=deployments.filter(d=>[d.name,d.definition?.sourceProvider,d.definition?.environment].some(x=>String(x??"").toLowerCase().includes(q)));
  $("rows").replaceChildren();
  for(const d of filtered){
    const row=document.createElement("tr");cell(row,d.name);cell(row,d.definition?.sourceProvider);cell(row,d.definition?.environment);
    const td=cell(row,""),tag=document.createElement("span"),enabled=d.definition?.monitoringEnabled;
    tag.className="pill"+(enabled?" active":"");tag.textContent=enabled?"Enabled":"Disabled";td.append(tag);
    const dt=new Date(d.updatedAt);cell(row,Number.isNaN(dt.getTime())?"—":date.format(dt));$("rows").append(row);
  }
  $("table-wrap").hidden=!filtered.length;$("message").hidden=Boolean(filtered.length);
  $("message").textContent=deployments.length?"No matching deployments.":"No deployments yet. Create one below.";
}
async function health(){
  try{await request("/health/ready");$("health").textContent="Healthy";$("health").className="good";}
  catch{$("health").textContent="Unavailable";$("health").className="bad";}
}
async function list(){
  const result=await request("/api/v1/deployments",{authenticated:true});
  const data=await result.json();if(!Array.isArray(data))throw new Error("Invalid API response");
  deployments=data;loaded=true;$("count").textContent=String(data.length);$("monitored").textContent=String(data.filter(d=>d.definition?.monitoringEnabled).length);
  $("updated").textContent="Updated "+date.format(new Date());render();
}
function signout(){auth=null;loaded=false;deployments=[];$("rows").replaceChildren();$("workspace").hidden=true;$("login-panel").hidden=false;$("refresh").disabled=true;$("count").textContent="—";$("monitored").textContent="—";$("create-message").textContent="";$("password").value="";}
async function availability(){
  if(location.protocol!=="https:"){$("availability").textContent="Sign-in requires the HTTPS domain." ;return;}
  try{const p=await(await request("/dashboard/status")).json();if(!p.enabled)throw new Error();
    $("availability").textContent="Use your private demo password.";$("password").disabled=false;$("signin").disabled=false;
  }catch{$("availability").textContent="Secure API access is not configured yet. Health checks remain available.";}
}
$("login").addEventListener("submit",async e=>{
  e.preventDefault();$("signin").disabled=true;$("auth-message").textContent="Signing in…";
  try{const bytes=new TextEncoder().encode("demo:"+$("password").value);auth="Basic "+btoa(Array.from(bytes,b=>String.fromCharCode(b)).join(""));$("password").value="";await list();$("login-panel").hidden=true;$("workspace").hidden=false;$("refresh").disabled=false;$("auth-message").textContent="";}
  catch(error){auth=null;$("auth-message").textContent=error.status===401?"Incorrect password.":error.message;}
  finally{$("signin").disabled=false;}
});
$("logout").addEventListener("click",signout);
$("refresh").addEventListener("click",async()=>{if(!auth)return;$("refresh").disabled=true;try{await Promise.all([health(),list()]);}catch(e){if(e.status===401){signout();$("auth-message").textContent="Please sign in again.";}else{$("message").hidden=false;$("message").textContent=e.message;}}finally{$("refresh").disabled=!auth;}});
$("search").addEventListener("input",()=>{if(loaded)render();});
$("create").addEventListener("submit",async e=>{
  e.preventDefault();if(!auth)return;const form=new FormData(e.currentTarget);
  const payload={name:form.get("name"),definition:{environment:form.get("environment"),sourceProvider:"yandex",sourceEndpoint:form.get("endpoint"),application:{image:form.get("image"),port:Number(form.get("port")),cpuMillicores:Number(form.get("cpu")),memoryMegabytes:Number(form.get("memory")),settings:{},secretReferences:{}},healthCheck:{path:form.get("path"),intervalSeconds:30,timeoutSeconds:5,failureThreshold:3,recoveryThreshold:2},traffic:{driver:"simulation",recordName:form.get("record")},recovery:{mode:"NotifyOnly"},monitoringEnabled:form.has("monitor")}};
  $("submit").disabled=true;$("create-message").textContent="Creating…";
  try{await request("/api/v1/deployments",{method:"POST",authenticated:true,headers:{"Content-Type":"application/json"},body:JSON.stringify(payload)});$("create-message").textContent="Deployment created.";e.target.elements.name.value="";try{await list();}catch{$("create-message").textContent="Created. Refresh to reload the list.";}}
  catch(error){if(error.status===401){signout();$("auth-message").textContent="Please sign in again.";}else $("create-message").textContent=error.message;}
  finally{$("submit").disabled=false;}
});
health();availability();
