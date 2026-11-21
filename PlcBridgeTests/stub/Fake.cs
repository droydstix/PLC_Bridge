// TEST STUB ONLY - an in-memory fake Logix PLC with the same API surface PlcClient uses from libplctag.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
namespace libplctag {
  public enum PlcType { ControlLogix }
  public enum Protocol { ab_eip }
  public static class FakePlc {
    public class T { public ushort Type; public byte[] Data; public int Elem; public uint Dim; }
    public static readonly Dictionary<string,T> Tags = new Dictionary<string,T>(StringComparer.OrdinalIgnoreCase);
    public static readonly object L = new object();
    public static bool Offline = false;
    static void Add(string n, ushort type, int elem, uint dim=0){ Tags[n]=new T{Type=(ushort)(type | (dim>0?0x2000:0)),Elem=elem,Dim=dim,Data=new byte[elem*(dim>0?(int)dim:1)]}; }
    static FakePlc(){
      Add("LLM_Enable",0xC1,1); Add("LLM_Active",0xC1,1); Add("LLM_Heartbeat",0xC4,4); Add("LLM_Heartbeat_Last",0xC4,4);
      Add("Pos_Min_mm",0xCA,4); Add("Pitch_in",0xCA,4); Add("Counts",0xC4,4,4); Add("Mode",0xC3,2);
      Add("o_Conveyor_Run",0xC1,1); Add("Safety_OK",0xC1,1); Add("Local:1:O",0x8FFF,8); Add("Recipe",0x8ABC,16);
      Add("Program:P01.SR04_x",0xCA,4); Add("Program:P01.Step",0xC4,4);
      BitConverter.GetBytes(3.5f).CopyTo(Tags["Pos_Min_mm"].Data,0);
      BitConverter.GetBytes(1.0f).CopyTo(Tags["Pitch_in"].Data,0);
      Dir=Environment.GetEnvironmentVariable("FAKEPLC_DIR");
      if(Dir!=null && System.IO.File.Exists(System.IO.Path.Combine(Dir,"mem.txt")))
        foreach(var ln in System.IO.File.ReadAllLines(System.IO.Path.Combine(Dir,"mem.txt"))){ var kv=ln.Split('\t'); if(Tags.ContainsKey(kv[0]) && !kv[0].StartsWith("LLM_")) Tags[kv[0]].Data=Convert.FromBase64String(kv[1]); }
      new Thread(Scan){IsBackground=true}.Start();
    }
    public static string Dir;
    public static void Save(){ if(Dir==null) return; System.IO.File.WriteAllLines(System.IO.Path.Combine(Dir,"mem.txt"), Tags.Select(k=>k.Key+"\t"+Convert.ToBase64String(k.Value.Data))); }
    // test hooks: files dropped in FAKEPLC_DIR stand in for the person at the machine / a pulled cable
    static void Hooks(){ if(Dir==null) return;
      var a=System.IO.Path.Combine(Dir,"arm"); if(System.IO.File.Exists(a)){ System.IO.File.Delete(a); Tags["LLM_Enable"].Data[0]=1; }
      // "gate" = the controller has the permit tag at all; "permit" / "unpermit" = the HMI button pressed / the 60 s ran out
      var g=System.IO.Path.Combine(Dir,"gate"); if(System.IO.File.Exists(g) && !Tags.ContainsKey("LLM_Online_Permit")) Add("LLM_Online_Permit",0xC1,1);
      var p1=System.IO.Path.Combine(Dir,"permit"); if(System.IO.File.Exists(p1)){ System.IO.File.Delete(p1); if(Tags.ContainsKey("LLM_Online_Permit")) Tags["LLM_Online_Permit"].Data[0]=1; }
      var p0=System.IO.Path.Combine(Dir,"unpermit"); if(System.IO.File.Exists(p0)){ System.IO.File.Delete(p0); if(Tags.ContainsKey("LLM_Online_Permit")) Tags["LLM_Online_Permit"].Data[0]=0; }
      Offline=System.IO.File.Exists(System.IO.Path.Combine(Dir,"offline")); }
    // B11_LLM_Bridge: unlatch LLM_Enable when the heartbeat is stale for 2 s; LLM_Active = enabled and fresh.
    static void Scan(){
      var last=DateTime.UtcNow; int lastHb=0;
      while(true){ lock(L){ Hooks();
          int hb=BitConverter.ToInt32(Tags["LLM_Heartbeat"].Data,0);
          if(hb!=lastHb){lastHb=hb; last=DateTime.UtcNow; BitConverter.GetBytes(hb).CopyTo(Tags["LLM_Heartbeat_Last"].Data,0);}
          bool en=Tags["LLM_Enable"].Data[0]!=0;
          bool stale=en && (DateTime.UtcNow-last).TotalSeconds>2.0;
          if(!en) last=DateTime.UtcNow;   // TON only runs while armed
          if(stale){Tags["LLM_Enable"].Data[0]=0; en=false;}
          Tags["LLM_Active"].Data[0]=(byte)(en?1:0);
        } Thread.Sleep(20); }
    }
    public static byte[] Listing(string scope){
      var ms=new System.IO.MemoryStream(); uint id=1;
      IEnumerable<KeyValuePair<string,T>> src;
      if(scope==""){
        src=Tags.Where(k=>!k.Key.StartsWith("Program:"));
        foreach(var p in Tags.Keys.Where(k=>k.StartsWith("Program:")).Select(k=>k.Split('.')[0]).Distinct())
          W(ms,id++,0x0068,0,0,p);
      } else src=Tags.Where(k=>k.Key.StartsWith(scope+".")).Select(k=>new KeyValuePair<string,T>(k.Key.Substring(scope.Length+1),k.Value));
      foreach(var k in src) W(ms,id++,k.Value.Type,(ushort)k.Value.Elem,k.Value.Dim,k.Key);
      return ms.ToArray();
    }
    static void W(System.IO.MemoryStream ms,uint id,ushort type,ushort el,uint d0,string name){
      ms.Write(BitConverter.GetBytes(id)); ms.Write(BitConverter.GetBytes(type)); ms.Write(BitConverter.GetBytes(el));
      ms.Write(BitConverter.GetBytes(d0)); ms.Write(BitConverter.GetBytes(0u)); ms.Write(BitConverter.GetBytes(0u));
      var b=Encoding.ASCII.GetBytes(name); ms.Write(BitConverter.GetBytes((ushort)b.Length)); ms.Write(b);
    }
  }
  public class Tag : IDisposable {
    public string Name {get;set;} public string Gateway {get;set;} public string Path {get;set;}
    public PlcType? PlcType {get;set;} public Protocol? Protocol {get;set;} public TimeSpan Timeout {get;set;}
    public int? ElementCount {get;set;}
    byte[] _buf=new byte[0]; FakePlc.T _t; int _off; bool _listing; int _bit=-1;
    public void Initialize(){
      if(FakePlc.Offline) throw new Exception("ErrorTimeout");
      if(Name=="@tags"||Name.EndsWith(".@tags")){_listing=true;return;}
      var n=Name; var m=System.Text.RegularExpressions.Regex.Match(n,@"\.(\d+)$");
      if(m.Success && !FakePlc.Tags.ContainsKey(n)){_bit=int.Parse(m.Groups[1].Value); n=n.Substring(0,m.Index);}
      int idx=0; var a=System.Text.RegularExpressions.Regex.Match(n,@"\[(\d+)\]$");
      if(a.Success){idx=int.Parse(a.Groups[1].Value); n=n.Substring(0,a.Index);}
      lock(FakePlc.L){ if(!FakePlc.Tags.TryGetValue(n,out _t)) throw new Exception("ErrorNotFound"); }
      _off=idx*_t.Elem;
    }
    int Len => _listing?0: Math.Min(_t.Data.Length-_off, _t.Elem*(ElementCount??1));
    public void Read(){
      if(FakePlc.Offline) throw new Exception("ErrorTimeout");
      lock(FakePlc.L){ if(_listing){_buf=FakePlc.Listing(Name=="@tags"?"":Name.Substring(0,Name.Length-6));return;}
        _buf=new byte[Len]; Array.Copy(_t.Data,_off,_buf,0,_buf.Length);} }
    public void Write(){ if(FakePlc.Offline) throw new Exception("ErrorTimeout"); lock(FakePlc.L){ Array.Copy(_buf,0,_t.Data,_off,_buf.Length); FakePlc.Save(); } }
    public byte[] GetBuffer()=>(byte[])_buf.Clone();
    public bool GetBit(int i){ int b=_bit>=0?_bit:i; return (_buf[b/8]>>(b%8)&1)!=0; }
    public void SetBit(int i,bool v){ int b=_bit>=0?_bit:i; if(v)_buf[b/8]|=(byte)(1<<(b%8)); else _buf[b/8]&=(byte)~(1<<(b%8)); }
    public sbyte GetInt8(int o)=>(sbyte)_buf[o]; public byte GetUInt8(int o)=>_buf[o];
    public short GetInt16(int o)=>BitConverter.ToInt16(_buf,o); public ushort GetUInt16(int o)=>BitConverter.ToUInt16(_buf,o);
    public int GetInt32(int o)=>BitConverter.ToInt32(_buf,o); public uint GetUInt32(int o)=>BitConverter.ToUInt32(_buf,o);
    public long GetInt64(int o)=>BitConverter.ToInt64(_buf,o); public float GetFloat32(int o)=>BitConverter.ToSingle(_buf,o);
    public double GetFloat64(int o)=>BitConverter.ToDouble(_buf,o); public string GetString(int o)=>"";
    public void SetInt8(int o,sbyte v)=>_buf[o]=(byte)v; public void SetUInt8(int o,byte v)=>_buf[o]=v;
    public void SetInt16(int o,short v)=>BitConverter.GetBytes(v).CopyTo(_buf,o); public void SetUInt16(int o,ushort v)=>BitConverter.GetBytes(v).CopyTo(_buf,o);
    public void SetInt32(int o,int v)=>BitConverter.GetBytes(v).CopyTo(_buf,o); public void SetUInt32(int o,uint v)=>BitConverter.GetBytes(v).CopyTo(_buf,o);
    public void SetInt64(int o,long v)=>BitConverter.GetBytes(v).CopyTo(_buf,o); public void SetFloat32(int o,float v)=>BitConverter.GetBytes(v).CopyTo(_buf,o);
    public void SetFloat64(int o,double v)=>BitConverter.GetBytes(v).CopyTo(_buf,o); public void SetString(int o,string v){}
    public void Dispose(){}
  }
}
