// TEST STUB ONLY - imitates the shape of the Logix Designer SDK C# client so the helper's reflection can be tested.
// The "controller" is the text file named by PLCBRIDGE_FAKE_CTRL: line 1 = mode, later lines = a log of what was done to it.
using System; using System.IO; using System.Linq; using System.Threading; using System.Threading.Tasks; using System.Collections.Generic;
namespace RockwellAutomation.LogixDesigner {
  public interface IOperationEvent {}
  public class StdOutEventLogger : IOperationEvent {}
  public class LogixProject : IDisposable {
    public enum ImportCollisionOptions { OverwriteOnColl, UseExistingOnColl }
    public enum RequestedControllerMode { Run, Program, Test }
    public enum ControllerMode { Run, Program, Faulted, Test }
    public enum ConnectedState { Unknown, Offline, Connected, Online }
    string _path; string _comm=""; bool _online; public static int Disposed;
    static string Ctl => Environment.GetEnvironmentVariable("PLCBRIDGE_FAKE_CTRL");
    static string Mode { get { return File.ReadAllLines(Ctl)[0].Trim(); } set { var l=File.ReadAllLines(Ctl); l[0]=value; File.WriteAllLines(Ctl,l); } }
    static void Did(string s) { File.AppendAllText(Ctl, s+"\n"); }
    void Reach() { if(_comm.Contains("unreachable")) throw new InvalidOperationException("Failed to connect to controller at "+_comm); }
    public static async Task<LogixProject> OpenLogixProjectAsync(string path, IOperationEvent logger = null, CancellationToken ct = default) { await Task.Delay(int.Parse(Environment.GetEnvironmentVariable("PLCBRIDGE_FAKE_OPEN_MS")??"20")); if(!File.Exists(path)) throw new FileNotFoundException(path); var t=File.ReadAllText(path); return new LogixProject{_path=path,_comm=t.StartsWith("ACD@")?t.Substring(4).Split('|')[0]:""}; }
    public static async Task<LogixProject> OpenLogixProjectAsync(string path, IEnumerable<IOperationEvent> loggers, CancellationToken ct = default) { await Task.Delay(1); throw new Exception("wrong overload"); }
    public static async Task<LogixProject> UploadToNewProjectAsync(string path, string commPath, IOperationEvent logger = null, CancellationToken ct = default) { await Task.Delay(20); var p=new LogixProject{_path=path,_comm=commPath}; p.Reach(); File.WriteAllText(path,"ACD@"+commPath+"|uploaded in "+Mode); Did("upload"); return p; }
    public async Task SaveAsAsync(string dest, bool overwrite = false, bool detailedL5x = false, CancellationToken ct = default) { await Task.Delay(10); if(File.Exists(dest)&&!overwrite) throw new IOException("exists"); File.WriteAllText(dest,"<L5X from='"+_path+"'/>"); }
    public async Task SaveAsync(CancellationToken ct = default) { await Task.Delay(5); File.AppendAllText(_path,"|saved"); }
    public async Task PartialExportToXmlFileAsync(string xPath, string filePath, CancellationToken ct = default) { await Task.Delay(5); if(xPath.Contains("Nope")) throw new InvalidOperationException("XPath not found: "+xPath); File.WriteAllText(filePath,"<part xpath=\""+xPath+"\"/>"); }
    public async Task PartialImportFromXmlFileAsync(string xPath, string filePath, ImportCollisionOptions opt, bool continueOnErrors = false, CancellationToken ct = default) { await Task.Delay(5); if(xPath.Contains("Bad")) throw new InvalidOperationException("import failed"); File.AppendAllText(_path,"|import:"+Path.GetFileName(filePath)+":"+opt); }
    public async Task SetCommunicationsPathAsync(string p, CancellationToken ct = default) { await Task.Delay(2); _comm=p; }
    public async Task<string> GetCommunicationsPathAsync(CancellationToken ct = default) { await Task.Delay(2); return _comm; }
    public async Task<ControllerMode> ReadControllerModeAsync(CancellationToken ct = default) { await Task.Delay(2); Reach(); return Enum.Parse<ControllerMode>(Mode); }
    public async Task<ConnectedState> ReadConnectedStateAsync(CancellationToken ct = default) { await Task.Delay(2); return _online?ConnectedState.Online:ConnectedState.Offline; }
    public async Task GoOnlineAsync(CancellationToken ct = default) { await Task.Delay(5); Reach(); if(File.ReadAllText(_path).Contains("mismatch")) throw new InvalidOperationException("project does not match the controller"); _online=true; }
    public async Task GoOfflineAsync(CancellationToken ct = default) { await Task.Delay(2); _online=false; }
    public async Task ChangeControllerModeAsync(RequestedControllerMode m, CancellationToken ct = default) { await Task.Delay(5); Reach(); Mode=m.ToString(); Did("mode:"+m); }
    public async Task DownloadAsync(CancellationToken ct = default) { await Task.Delay(10); Reach(); if(Mode!="Program") throw new InvalidOperationException("controller is not in program mode"); Did("download:"+File.ReadAllText(_path)); }
    public void Dispose(){ Disposed++; }
  }
}
