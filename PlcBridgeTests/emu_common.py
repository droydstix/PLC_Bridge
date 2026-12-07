import json, os, subprocess, sys, time, urllib.request, urllib.error, shutil
ROOT=os.path.dirname(os.path.abspath(__file__)); EXE=os.path.join(ROOT,"testbuild","bin","Debug","net10.0","PlcBridge"+(".exe" if os.name=="nt" else "")); URL="http://127.0.0.1:8765/mcp"
proc=None
def start(l5x, ex, scan=10, ttl=120):
    global proc
    shutil.rmtree(ex,ignore_errors=True); os.makedirs(ex)
    json.dump({"exchangeDir":"","mode":"open","heartbeatMs":200,"leaseTtlS":ttl,"mcp":{"enabled":True,"port":8765},
               "emulator":{"enabled":True,"l5x":l5x,"scanMs":scan}},open(ex+"/bridge.json","w"))
    proc=subprocess.Popen([EXE,ex+"/bridge.json"],stdout=open(ex+"/bridge.out","w"),stderr=subprocess.STDOUT)
    for _ in range(150):
        if proc.poll() is not None: sys.exit("bridge exited: "+open(ex+"/bridge.out").read()[-800:])
        try: urllib.request.urlopen(urllib.request.Request(URL,method="GET"),timeout=1)
        except urllib.error.HTTPError: return
        except Exception: time.sleep(0.1)
    sys.exit("no start")
def stop():
    proc.kill(); proc.wait(10)
n=[0]
def call(tool,**args):
    n[0]+=1
    rq=urllib.request.Request(URL,data=json.dumps({"jsonrpc":"2.0","id":n[0],"method":"tools/call","params":{"name":tool,"arguments":args}}).encode(),headers={"Content-Type":"application/json","MCP-Protocol-Version":"2025-11-25"},method="POST")
    b=json.loads(urllib.request.urlopen(rq,timeout=30).read()); return json.loads(b["result"]["content"][0]["text"])
def rd(*tags):
    r=call("read_tags",tags=list(tags)); return [v.get("value",("ERR",v.get("error"))) for v in r["values"]]
def sset(**kv): return call("sim_set",sets=[{"name":k,"value":v} for k,v in kv.items()])
def sset2(pairs): return call("sim_set",sets=[{"name":k,"value":v} for k,v in pairs])
