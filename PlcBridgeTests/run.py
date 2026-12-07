import json, os, subprocess, sys, time, urllib.request, urllib.error, shutil, signal
ROOT=".."; EX=ROOT+"/t/ex"; FK=ROOT+"/t/fake"
EXE=ROOT+"/testbuild/bin/Debug/net10.0/PlcBridge"
URL="http://127.0.0.1:8765/mcp"
shutil.rmtree(EX,ignore_errors=True); shutil.rmtree(FK,ignore_errors=True); os.makedirs(EX); os.makedirs(FK)
def cfg(token=""):
    json.dump({"plc":{"gateway":"x","path":"1,0","timeoutMs":500},"exchangeDir":"","mode":"open","heartbeatMs":200,
               "leaseTtlS":5,"leaseMaxS":30,"mcp":{"enabled":True,"port":8765,"token":token}},open(EX+"/bridge.json","w"))
proc=None
def start(token=""):
    global proc
    cfg(token)
    proc=subprocess.Popen([EXE,EX+"/bridge.json"],env=dict(os.environ,FAKEPLC_DIR=FK),stdout=open(ROOT+"/t/bridge.out","a"),stderr=subprocess.STDOUT)
    for _ in range(100):
        try:
            urllib.request.urlopen(urllib.request.Request(URL,method="GET"),timeout=1)
        except urllib.error.HTTPError: return
        except Exception: time.sleep(0.1)
    sys.exit("bridge did not start")
def stop(kill=False):
    proc.send_signal(signal.SIGKILL if kill else signal.SIGINT); proc.wait(10)
nid=[0]
def post(body,headers=None,method="POST"):
    h={"Content-Type":"application/json","Accept":"application/json, text/event-stream"}; h.update(headers or {})
    rq=urllib.request.Request(URL,data=None if body is None else json.dumps(body).encode(),headers=h,method=method)
    try:
        r=urllib.request.urlopen(rq,timeout=20); t=r.read().decode(); return r.status,(json.loads(t) if t else None)
    except urllib.error.HTTPError as e:
        t=e.read().decode(); return e.code,(json.loads(t) if t else None)
MV="2026-07-28"
def modern(method,params=None,name=None,ver=MV,hver=None,hmethod=None,hname=None):
    nid[0]+=1; p=dict(params or {}); p["_meta"]={"io.modelcontextprotocol/protocolVersion":ver,"io.modelcontextprotocol/clientInfo":{"name":"t","version":"0"},"io.modelcontextprotocol/clientCapabilities":{}}
    h={"MCP-Protocol-Version":hver or ver,"Mcp-Method":hmethod or method}
    if name or hname: h["Mcp-Name"]=hname or name
    return post({"jsonrpc":"2.0","id":nid[0],"method":method,"params":p},h)
def call(tool,legacy=False,**args):
    if legacy:
        nid[0]+=1; s,b=post({"jsonrpc":"2.0","id":nid[0],"method":"tools/call","params":{"name":tool,"arguments":args}},{"MCP-Protocol-Version":"2025-11-25"})
    else: s,b=modern("tools/call",{"name":tool,"arguments":args},name=tool)
    assert s==200,(s,b)
    return json.loads(b["result"]["content"][0]["text"]),b["result"]
fails=[]; n=[0]
def ok(cond,label,detail=""):
    n[0]+=1; print(("PASS " if cond else "FAIL ")+label+(("  -> "+str(detail)[:300]) if not cond else ""))
    if not cond: fails.append(label)
def val(r): return r["values"][0].get("value")
def arm(): open(FK+"/arm","w").close(); time.sleep(0.4)

start()
# --- protocol ---
s,b=post({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}})
ok(s==200 and b["result"]["protocolVersion"]=="2025-06-18" and "tools" in b["result"]["capabilities"],"legacy initialize negotiates 2025-06-18",b)
s,b=post({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2099-01-01"}})
ok(b["result"]["protocolVersion"]=="2025-11-25","legacy initialize falls back to newest legacy version",b)
s,b=post({"jsonrpc":"2.0","method":"notifications/initialized"}); ok(s==202 and b is None,"notification -> 202 no body",(s,b))
s,b=post({"jsonrpc":"2.0","id":2,"method":"tools/list"},{"MCP-Protocol-Version":"2025-11-25"})
ok(s==200 and len(b["result"]["tools"])==31 and "resultType" not in b["result"],"legacy tools/list = 31 tools",b)
s,b=post({"jsonrpc":"2.0","id":3,"method":"nope"},{"MCP-Protocol-Version":"2025-11-25"}); ok(s==200 and b["error"]["code"]==-32601,"legacy unknown method -> -32601",(s,b))
s,b=modern("server/discover"); ok(s==200 and b["result"]["supportedVersions"][0]==MV and b["result"]["resultType"]=="complete" and "io.modelcontextprotocol/serverInfo" in b["result"]["_meta"],"modern server/discover",b)
s,b=modern("tools/list"); ok(s==200 and b["result"]["resultType"]=="complete" and b["result"]["ttlMs"]>0 and b["result"]["cacheScope"] in("public","private"),"modern tools/list has resultType/ttlMs/cacheScope",b)
import re
names=[t["name"] for t in b["result"]["tools"]]; ok(all(re.fullmatch(r"[A-Za-z0-9_.-]{1,64}",x) for x in names) and all(t["inputSchema"]["type"]=="object" for t in b["result"]["tools"]),"tool names and schemas well-formed",names)
s,b=modern("tools/list",hver="2025-11-25"); ok(s==400 and b["error"]["code"]==-32020,"version header/body mismatch -> 400 -32020",(s,b))
s,b=modern("tools/list",hmethod="tools/call"); ok(s==400 and b["error"]["code"]==-32020,"Mcp-Method mismatch -> 400 -32020",(s,b))
s,b=modern("tools/call",{"name":"status","arguments":{}},hname="read_tags"); ok(s==400 and b["error"]["code"]==-32020,"Mcp-Name mismatch -> 400 -32020",(s,b))
s,b=modern("tools/call",{"name":"status","arguments":{}}); ok(s==400 and b["error"]["code"]==-32020,"Mcp-Name missing -> 400 -32020",(s,b))
s,b=modern("tools/call",{"name":"status","arguments":{}},hname="=?base64?c3RhdHVz?="); ok(s==200,"Mcp-Name base64 sentinel accepted",(s,b))
s,b=modern("tools/list",ver="2031-01-01"); ok(s==400 and b["error"]["code"]==-32022 and MV in b["error"]["data"]["supported"] and b["error"]["data"]["requested"]=="2031-01-01","unsupported version -> 400 -32022 with supported list",(s,b))
s,b=post({"jsonrpc":"2.0","id":9,"method":"tools/list"},{"MCP-Protocol-Version":"2031-01-01"}); ok(s==400 and b["error"]["code"]==-32022,"unknown header version, no _meta -> -32022",(s,b))
s,b=modern("resources/list"); ok(s==404 and b["error"]["code"]==-32601,"modern unknown method -> 404 -32601",(s,b))
s,b=modern("tools/call",{"name":"bogus","arguments":{}},name="bogus"); ok(b["error"]["code"]==-32602,"unknown tool -> -32602",(s,b))
s,b=post(None,method="GET"); ok(s==405,"GET -> 405",s)
s,b=post(None,method="DELETE"); ok(s==405,"DELETE -> 405",s)
s,b=post({"jsonrpc":"2.0","id":1,"method":"tools/list"},{"Origin":"http://evil.example"}); ok(s==403,"foreign Origin -> 403",s)
s,b=post({"jsonrpc":"2.0","id":1,"method":"tools/list"},{"Origin":"http://localhost:3000"}); ok(s==200,"localhost Origin allowed",s)
rq=urllib.request.Request(URL,data=b"{not json",headers={"Content-Type":"application/json"},method="POST")
try: urllib.request.urlopen(rq); c=200
except urllib.error.HTTPError as e: c=e.code; eb=json.loads(e.read())
ok(c==400 and eb["error"]["code"]==-32700,"bad JSON -> 400 -32700",c)
s,b=post([{"jsonrpc":"2.0","id":1,"method":"tools/list"}]); ok(s==400,"batch array rejected",s)

# --- no lease: heartbeat must NOT run ---
st,_=call("status"); ok(st["ok"] and st["lease"] is None and st["heartbeat_running"] is False and st["version"].startswith("2."),"status: no lease, heartbeat not running",st)
h1=val(call("read_tags",tags=["LLM_Heartbeat"])[0]); time.sleep(1); h2=val(call("read_tags",tags=["LLM_Heartbeat"])[0])
ok(h1==h2,"PLC heartbeat tag frozen without a lease",(h1,h2))
arm(); time.sleep(2.6); ok(val(call("read_tags",tags=["LLM_Enable"])[0]) is False,"arming without a lease: PLC unlatches LLM_Enable in ~2 s")
r,res=call("write_tags",writes=[{"name":"Pos_Min_mm","value":5.0}]); ok(not r["ok"] and "lease" in r["error"] and res["isError"] is True,"write without lease refused",r)
r,_=call("read_tags",tags=["Pos_Min_mm","Pitch_in",{"name":"Counts","count":4},"Program:P01.SR04_x"]); ok(r["ok"] and r["values"][0]["value"]==3.5 and r["values"][2]["value"]==[0,0,0,0],"reads work with no lease",r)
r,_=call("read_tags",tags=["DoesNotExist"]); ok(not r["ok"] and "error" in r["values"][0],"read of missing tag reports error per tag",r)
r,_=call("list_tags",filter="^LLM_"); ok(r["count"]==4,"list_tags filter",r)
r,_=call("list_tags",limit=3); ok(r.get("truncated") and len(r["tags"])==3,"list_tags limit/truncated",r)
r,_=call("list_tags",scope="Program:P01"); ok(r["count"]==2,"list_tags program scope",r)

# --- lease + arm + write ---
r,_=call("lease_acquire",holder="agentA"); L=r.get("lease"); ok(r["ok"] and L,"lease_acquire",r)
time.sleep(0.6); h1=val(call("read_tags",tags=["LLM_Heartbeat"],lease=L)[0]); time.sleep(0.6); h2=val(call("read_tags",tags=["LLM_Heartbeat"],lease=L)[0]); ok(h2!=h1,"heartbeat runs with a lease",(h1,h2))
r,_=call("lease_acquire",holder="agentB"); ok(not r["ok"] and "agentA" in r["error"],"second holder refused",r)
r,_=call("write_tags",writes=[{"name":"Pos_Min_mm","value":5.0}],lease=L); ok(not r["ok"] and "LLM_Active = 0" in r["error"],"write refused while not armed",r)
arm()
r,_=call("write_tags",writes=[{"name":"Pos_Min_mm","value":5.0},{"name":"Mode","value":7}],lease=L); W1=r.get("revert_with")
ok(r["ok"] and r["results"][0]["old"]==3.5 and r["results"][0]["new"]==5.0 and r["results"][1]["new"]==7,"armed write: old/new/readback",r)
for t in ["o_Conveyor_Run","Safety_OK","LLM_Enable","Local:1:O.Data"]:
    r,_=call("write_tags",writes=[{"name":t,"value":1}],lease=L); ok(not r["ok"] and "blocked" in r["error"],"blocklist stops "+t,r)
r,_=call("write_tags",writes=[{"name":"Mode","value":1},{"name":"Safety_OK","value":1}],lease=L); ok(not r["ok"] and val(call("read_tags",tags=["Mode"],lease=L)[0])==7,"one blocked tag rejects the whole batch (nothing written)",r)
r,_=call("write_tags",writes=[{"name":"Recipe","value":1}],lease=L); ok(not r["ok"],"structure write refused",r)
r,_=call("write_tags",writes=[{"name":"Counts[1]","value":[11,12],"type":"dint"}],lease=L); W2=r.get("revert_with"); ok(r["ok"] and val(call("read_tags",tags=[{"name":"Counts","count":4}],lease=L)[0])==[0,11,12,0],"array slice write",r)
st,_=call("status"); ok(st["undo_count"]==2 and st["lease"]["holder"]=="agentA" and st["armed"] is True,"status shows lease, armed, 2 undo entries",st)
ok(os.path.exists(EX+"/state/undo.json") and len(json.load(open(EX+"/state/undo.json"))["Entries"])==2,"undo.json on disk has 2 entries")

# --- crash + restart: undo survives ---
stop(kill=True); start()
st,_=call("status"); ok(st["undo_count"]==2 and st["lease"] is None,"after crash+restart: undo kept, lease gone",st)
ok(val(call("read_tags",tags=["Pos_Min_mm"])[0])==5.0,"(fake PLC kept the changed value across restart)")
r,_=call("revert",request=W1,lease=L); ok(not r["ok"] and "not valid" in r["error"],"old lease id rejected after restart",r)
r,_=call("lease_acquire",holder="agentA"); L=r["lease"]; arm()
r,_=call("revert",request=W1,lease=L); ok(r["ok"],"revert of pre-crash write",r)
r,_=call("read_tags",tags=["Pos_Min_mm","Mode"],lease=L); ok(r["values"][0]["value"]==3.5 and r["values"][1]["value"]==0,"values restored to pre-write state",r)
r,_=call("revert",all=True,lease=L); ok(r["ok"] and val(call("read_tags",tags=[{"name":"Counts","count":4}],lease=L)[0])==[0,0,0,0],"revert all",r)
st,_=call("status"); ok(st["undo_count"]==0,"undo empty after reverts",st)
r,_=call("revert",request="nope",lease=L); ok(not r["ok"],"revert unknown id errors",r)

# --- journal ---
r,_=call("journal_add",text="FT step test done; nothing left changed",kind="finding",lease=L); ok(r["ok"],"journal_add",r)
r,_=call("journal_read",n=50); kinds=[e["kind"] for e in r["entries"]]
ok(set(["bridge","lease","write","revert","finding"])<=set(kinds) and r["entries"][-1]["who"]=="agentA","journal has auto entries + note, author = lease holder",kinds)
r,_=call("journal_read",kind="finding"); ok(r["total"]==1,"journal kind filter",r)

# --- watch keeps lease alive past ttl (5 s) ---
r,_=call("watch_start",tags=["LLM_Heartbeat","Pos_Min_mm"],interval_ms=100,duration_s=8,lease=L); WID=r.get("watch"); ok(r["ok"] and WID,"watch_start",r)
time.sleep(7); st,_=call("status"); ok(st["lease"] is not None and st["armed"] is True,"lease + arm held during 8 s watch (ttl 5 s)",st)
time.sleep(1.6); r,_=call("watch_get",watch=WID,rows=3,lease=L); ok(r["done"] and r["samples"]>60 and len(r["rows"])==3 and r["header"].startswith("t_ms"),"watch_get done with rows",r)

# --- lease expiry -> PLC disarms ---
time.sleep(5.6); st,_=call("status"); ok(st["lease"] is None and st["heartbeat_running"] is False,"lease expired after ttl with no calls",st)
time.sleep(2.4); r,_=call("read_tags",tags=["LLM_Active","LLM_Enable"]); ok(r["values"][0]["value"] is False and r["values"][1]["value"] is False,"PLC disarmed ~2 s after expiry",r)
r,_=call("write_tags",writes=[{"name":"Mode","value":3}],lease=L); ok(not r["ok"] and "not valid" in r["error"],"stale lease id rejected",r)
r,_=call("journal_read",kind="lease"); ok(any("expired" in e["text"] for e in r["entries"]),"expiry journaled")

# --- release ---
r,_=call("lease_acquire",holder="agentA",ttl_s=20); L=r["lease"]; arm(); ok(val(call("read_tags",tags=["LLM_Active"],lease=L)[0]) is True,"re-armed under new lease")
r,_=call("lease_renew",lease=L,ttl_s=9999); ok(r["ok"] and r["ttl_s"]==30,"lease_renew clamps ttl to leaseMaxS",r)
r,_=call("lease_release",lease="wrong"); ok(not r["ok"],"release with wrong id refused",r)
r,_=call("lease_release",lease=L); ok(r["ok"] and r["released"],"lease_release",r)
time.sleep(2.6); ok(val(call("read_tags",tags=["LLM_Active"])[0]) is False,"PLC disarmed ~2 s after release")

# --- legacy-era tool call works the same ---
r,res=call("status",legacy=True); ok(r["ok"] and "resultType" not in res,"legacy tools/call works",r)

# --- mailbox front end via plc.py ---
env=dict(os.environ,PLCBRIDGE_DIR=EX)
def cli(*a):
    p=subprocess.run([sys.executable,ROOT+"/plc.py",*a],env=env,capture_output=True,text=True,timeout=60)
    try: return json.loads(p.stdout)
    except Exception: return {"ok":False,"raw":p.stdout+p.stderr}
r=cli("read","Pos_Min_mm"); ok(r.get("ok") and r["values"][0]["value"]==3.5,"plc.py read (no lease)",r)
r=cli("write","Mode=4"); ok(not r.get("ok") and "lease" in r.get("error",""),"plc.py write without lease refused",r)
r=cli("lease","--ttl","20"); ok(r.get("ok"),"plc.py lease",r); arm()
r=cli("write","Mode=4"); rid=r.get("revert_with"); ok(r.get("ok") and r["results"][0]["new"]==4,"plc.py write with saved lease",r)
r=cli("watch","--ms","50","--s","1","Mode"); ok(r.get("ok") and r["samples"]>=10,"plc.py watch",r)
r=cli("revert",rid); ok(r.get("ok"),"plc.py revert",r)
r=cli("note","mailbox smoke test"); ok(r.get("ok"),"plc.py note",r)
r=cli("journal","3"); ok(r.get("ok") and r["entries"][-1]["who"]=="claude-cli","plc.py journal",r)
r=cli("status"); ok(r.get("lease",{}) and r["lease"]["holder"]=="claude-cli","plc.py status shows lease",r)
r=cli("release"); ok(r.get("ok") and not os.path.exists(EX+"/state/cli_lease.json"),"plc.py release clears saved lease",r)

# --- PLC offline ---
open(FK+"/offline","w").close(); time.sleep(0.5)
r,_=call("read_tags",tags=["Mode"]); ok(not r["ok"],"PLC offline: read errors, bridge stays up",r)
time.sleep(2.5); st,_=call("status"); ok(st["heartbeat_ok"] is False and st["armed"] is None,"status reports comms down",st)
os.remove(FK+"/offline"); time.sleep(3); r,_=call("read_tags",tags=["Mode"]); ok(r["ok"],"PLC back: read recovers",r)

# --- corrupt undo file is set aside, not fatal ---
stop(); open(EX+"/state/undo.json","w").write("{garbage"); start()
st,_=call("status"); ok(st["ok"] and st["undo_count"]==0 and any(f.startswith("undo.json.bad_") for f in os.listdir(EX+"/state")),"corrupt undo.json moved aside",st)

# --- token ---
stop(); start(token="s3cret")
s,b=post({"jsonrpc":"2.0","id":1,"method":"tools/list"}); ok(s==401,"token set: no header -> 401",s)
s,b=post({"jsonrpc":"2.0","id":1,"method":"tools/list"},{"Authorization":"Bearer nope"}); ok(s==401,"token set: wrong token -> 401",s)
s,b=post({"jsonrpc":"2.0","id":1,"method":"tools/list"},{"Authorization":"Bearer s3cret"}); ok(s==200,"token set: right token -> 200",s)
stop()
print(f"\n{n[0]-len(fails)}/{n[0]} passed"); print("FAILED:",fails) if fails else None
