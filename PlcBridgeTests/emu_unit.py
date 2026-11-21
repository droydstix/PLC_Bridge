"""Emulator instruction tests against unit.L5X (a small synthetic controller). Build testbuild first. Uses port 8765."""
from emu_common import *
start(os.path.join(ROOT,"unit.L5X"),os.path.join(ROOT,"_run","emu0"))
fails=[]; cnt=[0]
def ok(c,label,d=""):
    cnt[0]+=1
    if not c: fails.append(label); print("FAIL",label,"->",str(d)[:300])
def near(a,b,tol): return abs(a-b)<=tol
time.sleep(0.5)
s=call("sim_status"); ok(s["runtime_errors"]==0 and not s["load_warnings"] and not s["not_emulated"],"clean load/run",(s["runtime_error_list"],s["load_warnings"],s["not_emulated"]))
ok(s["rungs"]==29 and s["st_routines"]==1 and s["drive_models"]==1,"counts",s)
v=rd("IR","RR","RD","NegDiv","Rnd","Rnd2","S8","Program:Main.Loc","Arr2[3]","P[1].Count","PAlias","P[2].On","P[3].Vals[2]")
ok(v[0]==3,"DINT/DINT truncates (7/2=3)",v); ok(near(v[1],2.8,1e-5),"DINT/REAL real",v); ok(v[2]==4,"3.5 stored to DINT rounds to even (4)",v)
ok(v[3]==-3,"CPT -7/2 = -3 (truncate toward zero)",v); ok(v[4]==2 and v[5]==4,"REAL->DINT round half to even (2.5->2, 3.5->4)",v)
ok(v[6]==-56,"SINT wraps 200 -> -56",v); ok(v[7]==12 and v[8]==12,"indirect index Arr[Idx], Arr2[Idx+1]",v)
ok(v[9]==5 and v[10]==5 and v[11] is True and near(v[12],1.5,0),"UDT array members, alias to member",v)
v=rd("BitOut","Bits","BitAlias","Bits.31","W"); ok(v[0] is True and v[1]==-2147483616 and v[2] is True and v[3] is True and v[4]==-1,"bit access incl. bit 31 sign, hex init, bit alias",v)
v=rd("Lim","LimWrap","Cmp1","RealEq","Mvm","Afi"); ok(v==[True,True,True,True,4095,False],"LIMIT, wrapped LIMIT, compare branch, REAL 0.1 equality, MVM, AFI",v)
v=rd("SubRan","Scans","FS_Count"); ok(v[0]==v[1] and v[1]>20 and v[2]==1,"JSR runs each scan; S:FS true exactly once",v)
v=rd("Arr2[5]","Arr2[6]","Arr2[7]","Arr2[8]","Str2","Str2.LEN","Str1.DATA[0]"); ok(v==[10,11,12,0,"hello",5,104],"COP array slice + STRING copy",v)
# ST
v=rd("st_sum","st_case","st_b","st_w","st_not","st_hex","st_exit","st_div","st_divr","st_mod","st_else","st_copy.Count","st_i")
ok(v[0]==22,"ST FOR..BY sum Arr[0,2,4,6,8]=22",v); ok(v[1]==200,"ST CASE range/list",v); ok(v[2] is True,"ST boolean expr precedence",v)
ok(v[3]==15 and v[4]==-1 and v[5]==33283,"ST bitwise AND, NOT 0 = -1, hex literal",v); ok(v[6]==7,"ST WHILE + EXIT",v)
ok(v[7]==3 and near(v[8],3.5,0) and v[9]==2,"ST int division, real division, MOD",v); ok(v[10]==2,"ST ELSIF (mixed case keywords)",v)
ok(v[11]==11 and v[12]==11,"ST struct copy then member math (5+4+2); FOR var after loop",v)
# AOI
t0=rd("AoiInst.Calls","AoiTotal","AoiOut","AoiEO","AoiInst.Gain","AoiInst.T1.PRE")
ok(t0[0]>1000 and near(t0[2],17.5,0) and t0[3] is True and near(t0[4],2.5,0) and t0[5]==300,"AOI: prescan ran once, input/output params, defaults, EnableOut",t0)
ok(abs((t0[0]-1000)-t0[1])<=2,"AOI InOut param writes through to caller tag",t0)
ok(rd("AoiInst.T1.DN")[0] is True,"timer inside AOI instance runs")
# edges, latches, counters
sset(A=True); time.sleep(0.15)
v=rd("Q","QL","Pulse","PulseCount","T.EN","T.TT","T.DN","TF.DN","st_case"); ok(v==[True,True,False,1,True,True,False,True,201],"A on: branch OR, OTL, ONS one scan only, TON timing, TOF DN, ST nested IF",v)
time.sleep(0.25); a=rd("T.ACC","T.DN","FT.ACC","FT.DN"); ok(250<=a[0]<=480 and a[1] is False,"TON ACC tracks real ms before PRE",a); ok(a[3] is True,"TONR done at 250 ms",a)
time.sleep(0.3); a=rd("T.ACC","T.DN","T.TT"); ok(a[1] is True and a[2] is False and 500<=a[0]<=540,"TON DN at PRE=500 ms, ACC stops",a)
r1=rd("TR.ACC")[0]; sset(A=False); time.sleep(0.15)
v=rd("Q","QL","T.DN","T.ACC","TF.DN","TF.TT","TR.EN"); ok(v==[False,True,False,0,True,True,False],"A off: OTE drops, latch holds, TON resets, TOF timing",v)
r2=rd("TR.ACC")[0]; time.sleep(0.2); r3=rd("TR.ACC")[0]; ok(r2>=r1 and r2==r3 and r2>600,"RTO retains ACC while false",(r1,r2,r3))
time.sleep(0.25); v=rd("TF.DN","TF.TT"); ok(v==[False,False],"TOF DN drops after 400 ms",v)
for i in range(3): sset(B=True); time.sleep(0.05); sset(B=False); time.sleep(0.05)
v=rd("CT.ACC","CT.DN","QL"); ok(v==[3,True,False],"CTU counts rising edges, DN at PRE; OTU unlatches",v)
sset(C=True); time.sleep(0.05); v=rd("CT.ACC","CT.DN","TR.ACC"); ok(v==[0,False,0],"RES clears counter and retentive timer",v); sset(C=False)
sset(A=True); time.sleep(0.05); sset(A=False); time.sleep(0.05); sset(A=True); time.sleep(0.05); ok(rd("PulseCount")[0]==3,"ONS fires once per rising edge",rd("PulseCount"))
# periodic task
p1=rd("Per")[0]; time.sleep(2.0); p2=rd("Per")[0]; ok(3<=p2-p1<=5,"periodic task at 500 ms (~4 runs in 2 s)",(p1,p2))
# drive model
sset(Run=True); time.sleep(0.5); h1=rd("Hz","Drv1:I.Active","Drv1:I.Ready"); time.sleep(0.9); h2=rd("Hz","Drv1:I.AtReference")
ok(5<h1[0]<25 and h1[1]==1 and h1[2]==1,"drive model ramps (30 Hz/s)",h1); ok(near(h2[0],30,0.01) and h2[1]==1,"drive reaches 30 Hz command",h2)
sset(Run=False); time.sleep(1.3); h3=rd("Hz","Drv1:I.Active"); ok(h3==[0,0],"drive ramps down and goes inactive",h3)
# bridge-level behaviour in emulator mode
r=call("read_tags",tags=["NoSuchTag"]); ok(not r["ok"] and "NotFound" in r["values"][0]["error"],"read of unknown tag errors (does not create it)",r)
r=call("read_tags",tags=["P[1]"]); ok(r["values"][0]["value"]=={"On":False,"Count":5,"Vals":[0.0,0.0,0.0]} or r["values"][0]["value"]["Count"]==5,"struct read returns members as JSON",r)
r=call("read_tags",tags=[{"name":"Arr[0]","count":3}]); ok(r["values"][0]["value"]==[10,11,12],"array read with count",r)
r=call("list_tags",filter="^Arr"); ok(r["count"]==2 and r["tags"][0]["type"]=="dint" and r["tags"][0]["dims"]=="10","list_tags from emulator",r)
r=call("write_tags",writes=[{"name":"I2","value":4}]); ok(not r["ok"] and "lease" in r["error"],"gated write still needs a lease in emulator mode",r)
r=call("sim_set",sets=[{"name":"P[9].Count","value":1}]); ok(not r["ok"],"sim_set out-of-range index reports error",r)
s=call("sim_status"); ok(s["runtime_errors"]==0,"no runtime errors at end",s["runtime_error_list"])
stop(); print(f"{cnt[0]-len(fails)}/{cnt[0]} passed"); print("FAILED",fails) if fails else None
