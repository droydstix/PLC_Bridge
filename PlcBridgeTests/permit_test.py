# Machine permit + approval, against the fake PLC (tag side) and the fake SDK (Studio 5000 side).
import json, os, subprocess, sys, time, urllib.request, urllib.error, shutil, threading
ROOT=os.path.dirname(os.path.abspath(__file__)); B=ROOT+"/pm"   # sandbox layout: adjust EXE and helper paths for Windows; EX=B+"/ex"; FK=B+"/fake"; W=B+"/work"
EXE=ROOT+"/testbuild/bin/Debug/net10.0/PlcBridge"; URL="http://127.0.0.1:8765/mcp"
shutil.rmtree(B,ignore_errors=True); [os.makedirs(d) for d in (EX,FK,W)]
CTL=W+"/controller.txt"; ANS=W+"/answer.txt"; open(CTL,"w").write("Run\n")
json.dump({"plc":{"gateway":"10.0.0.9","path":"1,0","timeoutMs":500},"exchangeDir":"","mode":"open","heartbeatMs":200,"mcp":{"enabled":True,"port":8765},
  "studio5000":{"helper":ROOT+"/s5k/bin/Debug/net10.0/PlcBridge.S5k","timeoutS":60,"allowOnline":True,"approvalTimeoutS":10,"roots":[B]}},open(EX+"/bridge.json","w"))
env=dict(os.environ,FAKEPLC_DIR=FK,PLCBRIDGE_S5K_SDK_DLL=ROOT+"/s5kfake/bin/Debug/net10.0/RockwellAutomation.LogixDesigner.CSClient.dll",PLCBRIDGE_FAKE_CTRL=CTL,PLCBRIDGE_TEST_APPROVAL_FILE=ANS,PLCBRIDGE_FAKE_OPEN_MS="1800")
proc=subprocess.Popen([EXE,EX+"/bridge.json"],env=env,stdout=open(EX+"/bridge.out","w"),stderr=subprocess.STDOUT)
for _ in range(100):
    try: urllib.request.urlopen(urllib.request.Request(URL,method="GET"),timeout=1)
    except urllib.error.HTTPError: break
    except Exception: time.sleep(0.1)
n=[0]
def call(tool,**a):
    n[0]+=1; rq=urllib.request.Request(URL,data=json.dumps({"jsonrpc":"2.0","id":n[0],"method":"tools/call","params":{"name":tool,"arguments":a}}).encode(),headers={"Content-Type":"application/json","MCP-Protocol-Version":"2025-11-25"},method="POST")
    return json.loads(json.loads(urllib.request.urlopen(rq,timeout=40).read())["result"]["content"][0]["text"])
fails=[]; cnt=[0]
def ok(c,label,d=""):
    cnt[0]+=1
    if not c: fails.append(label); print("FAIL",label,"->",str(d)[:600])
def mode(): return open(CTL).read().split("\n")[0].strip()
def hook(name): open(FK+"/"+name,"w").close(); time.sleep(0.5)
def answer(word):
    seen={}
    def run():
        for _ in range(200):
            if os.path.exists(ANS+".ask"): break
            time.sleep(0.05)
        else: return
        seen["text"]=open(ANS+".ask").read(); os.remove(ANS+".ask")
        if word is not None: open(ANS,"w").write(word)
    th=threading.Thread(target=run); th.start(); return seen,th
CP="AB_ETH-1\\10.0.0.9"; open(W+"/p.ACD","w").write("ACD@"+CP); open(W+"/other.ACD","w").write("ACD@AB_ETH-1\\10.0.0.77")
try:
    # controller without the permit rung: dialog alone, and it says so
    seen,th=answer("10.0.0.9"); e=call("s5k_set_mode",acd=W+"/p.ACD",mode="Program"); th.join()
    ok(e["ok"] and mode()=="Program" and e["machine_permit"]["state"]=="unavailable" and "no LLM_Online_Permit tag" in e["machine_permit"]["detail"],"no permit tag in the controller: falls back to the dialog, result says so",e)
    ok("NONE FROM THE MACHINE" in seen.get("text",""),"dialog says nobody at the machine confirmed",seen)
    # controller with the rung
    hook("gate")
    seen,th=answer("10.0.0.9"); e=call("s5k_set_mode",acd=W+"/p.ACD",mode="Run"); th.join()
    ok(not e["ok"] and mode()=="Program" and e["machine_permit"]["state"]=="missing" and e["approval"]["method"]=="none" and "text" not in seen and "permit button" in e["error"],"permit not given: refused, nobody asked, nothing changed",e)
    if os.path.exists(ANS): os.remove(ANS)
    hook("permit")
    seen,th=answer("10.0.0.9"); e=call("s5k_set_mode",acd=W+"/p.ACD",mode="Run"); th.join()
    ok(e["ok"] and mode()=="Run" and e["machine_permit"]["state"]=="given" and e["approval"]["approved"],"permit given + dialog approved -> done",e)
    ok("given at the machine HMI" in seen.get("text","") and "NONE FROM" not in seen["text"],"dialog shows the permit was given",seen)
    seen,th=answer(None); e=call("s5k_download",acd=W+"/p.ACD",stop_controller=True); th.join()
    ok(not e["ok"] and e["machine_permit"]["state"]=="given" and "download:" not in open(CTL).read() and mode()=="Run","permit given but dialog not answered -> refused",e)
    hook("unpermit")
    e=call("s5k_download",acd=W+"/p.ACD",stop_controller=True); ok(not e["ok"] and e["machine_permit"]["state"]=="missing" and "download:" not in open(CTL).read() and not os.path.exists(ANS+".ask"),"permit ran out: download refused before asking",e)
    hook("permit")
    seen,th=answer("10.0.0.9"); e=call("s5k_download",acd=W+"/p.ACD",stop_controller=True); th.join()
    ok(e["ok"] and "download:" in open(CTL).read() and mode()=="Program","permit + approval -> download",e)
    # slow preflight (as with the real SDK): a permit that runs out during it still counts, and one given during it counts too
    open(W+"/slow.ACD","w").write("ACD@"+CP+"|slow")
    hook("permit"); seen,th=answer("10.0.0.9")
    t2=threading.Timer(0.6,lambda: open(FK+"/unpermit","w").close()); t2.start()
    e=call("s5k_set_mode",acd=W+"/slow.ACD",mode="Run"); th.join(); ok(e["ok"] and e["machine_permit"]["state"]=="given" and "when the request arrived" in e["machine_permit"]["detail"] and mode()=="Run","permit pressed before a slow preflight still counts",e)
    time.sleep(0.6); seen,th=answer("10.0.0.9")
    t2=threading.Timer(0.6,lambda: open(FK+"/permit","w").close()); t2.start()
    e=call("s5k_set_mode",acd=W+"/slow.ACD",mode="Program"); th.join(); ok(e["ok"] and e["machine_permit"]["state"]=="given" and mode()=="Program","permit pressed during the preflight counts",e)
    hook("unpermit")
    # the agent cannot give itself the permit
    L=call("lease_acquire",holder="t"); hook("arm")
    w=call("write_tags",lease=L.get("lease"),writes=[{"name":"LLM_Online_Permit","value":True}]); ok("block" in json.dumps(w).lower() and not w.get("results",[{}])[0].get("ok",False),"write_tags to the permit tag is blocked",w)
    # read-only tools are not gated by the permit
    hook("unpermit"); e=call("s5k_online_status",acd=W+"/p.ACD"); ok(e["ok"] and "machine_permit" not in e,"online_status needs no permit",e)
    # another controller than the one the bridge's tag connection is on
    seen,th=answer("10.0.0.77"); e=call("s5k_set_mode",acd=W+"/other.ACD",mode="Run"); th.join()
    ok(e["machine_permit"]["state"]=="unavailable" and "not the target controller" in e["machine_permit"]["detail"] and "NONE FROM THE MACHINE" in seen.get("text",""),"other controller: permit unavailable, dialog says so",e)
    # tag connection down: cannot tell -> refuse
    open(FK+"/offline","w").close(); time.sleep(0.5)
    e=call("s5k_set_mode",acd=W+"/p.ACD",mode="Test"); ok(not e["ok"] and e["machine_permit"]["state"]=="error" and not os.path.exists(ANS+".ask"),"permit unreadable: refused, nobody asked",e)
    os.remove(FK+"/offline")
    j=call("journal_read",kind="s5k",limit=200); T=" ".join(x["text"] for x in j["entries"]); ok("machine permit: given" in T and "refused before asking" in T,"permit state journaled",T[-500:])
finally:
    proc.kill(); proc.wait(10)
print(f"{cnt[0]-len(fails)}/{cnt[0]} passed"); print("FAILED",fails) if fails else None
