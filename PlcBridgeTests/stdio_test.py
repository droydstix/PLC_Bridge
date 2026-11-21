import sys; sys.path.insert(0,"."); from emu_common import *
P=0;F=0
def ok(c,name,d=""):
    global P,F
    if c: P+=1
    else: F+=1; print("FAIL",name,str(d)[:300])
def relay(lines,url=URL,extra=[]):
    p=subprocess.run([EXE,"--mcp-stdio",url]+extra,input="\n".join(json.dumps(l) if not isinstance(l,str) else l for l in lines)+"\n",capture_output=True,text=True,timeout=60)
    return [json.loads(x) for x in p.stdout.splitlines() if x.strip()], p.stdout, p.stderr
start(ROOT+"/t/unit.L5X","/tmp/stdio_ex")
try:
    out,raw,err=relay([
      {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}},
      {"jsonrpc":"2.0","method":"notifications/initialized"},
      {"jsonrpc":"2.0","id":2,"method":"tools/list"},
      {"jsonrpc":"2.0","id":"abc","method":"tools/call","params":{"name":"status","arguments":{}}},
      "this is not json",
      {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"write_tags","arguments":{"writes":[{"name":"I2","value":4}]}}},
      {"jsonrpc":"2.0","id":5,"method":"no/such"},
    ])
    ok(len(out)==6,"one answer per request, none for the notification",raw[:400])
    ok(all("\n" not in x for x in raw.splitlines()) and raw.count("\n")==6,"one line per message")
    ok(out[0]["id"]==1 and out[0]["result"]["protocolVersion"]=="2025-06-18" and "serverInfo" in out[0]["result"],"initialize relayed",out[0])
    ok(out[1]["id"]==2 and len(out[1]["result"]["tools"])==34,"tools/list: 34 tools in emulator mode",len(out[1].get("result",{}).get("tools",[])))
    st=json.loads(out[2]["result"]["content"][0]["text"]); ok(out[2]["id"]=="abc" and st["ok"] and "EMULATOR" in json.dumps(st),"tools/call status, string id kept",st)
    ok(out[3]["id"] is None and out[3]["error"]["code"]==-32700,"bad line gets a parse error",out[3])
    w=json.loads(out[4]["result"]["content"][0]["text"]); ok(not w["ok"] and "lease" in w["error"],"write without a lease is refused through the relay",w)
    ok("error" in out[5] and out[5]["id"]==5,"unknown method error passes through",out[5])
    ok(err.strip()=="","nothing on stderr when all is well",err)
    # modern, stateless request (per-request _meta)
    V="2026-07-28"
    out,raw,err=relay([{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"status","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":V}}}])
    ok(len(out)==1 and "result" in out[0],"modern stateless call relayed with its headers",out)
finally:
    stop()
out,raw,err=relay([{"jsonrpc":"2.0","id":1,"method":"tools/list"},{"jsonrpc":"2.0","method":"notifications/x"}])
ok(len(out)==1 and out[0]["id"]==1 and "not running" in out[0]["error"]["message"],"bridge down: a clear error, no hang",out)
ok("relay" in err,"bridge down: reason on stderr",err)
print("stdio relay:",P,"passed,",F,"failed")
