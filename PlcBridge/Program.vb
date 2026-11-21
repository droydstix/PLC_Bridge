Option Strict Off
Option Infer On

Imports System.IO
Imports System.Text.Json

' PlcBridge v2 - EtherNet/IP bridge so an agent (or a person) can read/write a Logix PLC.
' Front ends on one core: file mailbox (exchangeDir\in -> exchangeDir\out) and an MCP endpoint (localhost HTTP).
' Usage: PlcBridge.exe [path\to\bridge.json] [--exit-after <seconds>]   |   PlcBridge.exe --approval-demo [result file]

Public Class PlcSettings
    Public Property Gateway As String = "192.168.1.10"
    Public Property Path As String = "1,0"
    Public Property TimeoutMs As Integer = 3000
End Class

Public Class McpSettings
    Public Property Enabled As Boolean = True
    Public Property Port As Integer = 8765
    ' Optional shared secret. When set, clients must send "Authorization: Bearer <token>".
    Public Property Token As String = ""
End Class

Public Class EmulatorSettings
    ' true = no real PLC: the bridge runs the logic from an L5X export itself
    Public Property Enabled As Boolean = False
    Public Property L5x As String = ""
    Public Property ScanMs As Integer = 10
    ' stand-in models for PowerFlex 525 drives and motion axes
    Public Property Models As Boolean = True
End Class

Public Class ProjectSettings
    ' L5X export the offline tools read (project_outline, get_routine, find_logic, describe_tag).
    ' Blank = use emulator.l5x. Relative to this file's folder.
    Public Property L5x As String = ""
End Class

Public Class Studio5000Settings
    ' PlcBridge.S5k.exe. Blank = look for its build next to the PlcBridge build.
    Public Property Helper As String = ""
    ' Folders the s5k tools may read and write. Empty = the parent of this file's folder.
    Public Property Roots As New List(Of String)
    Public Property TimeoutS As Integer = 900
    ' Online tools (status, upload, download, mode change). Download and mode change always ask a person at this PC.
    Public Property AllowOnline As Boolean = False
    ' Seconds the approval dialog waits before it counts as NO (10 to 300).
    Public Property ApprovalTimeoutS As Integer = 60
    ' BOOL in the controller that a person sets at the machine (HMI button, clears itself). Read before the approval dialog.
    Public Property PermitTag As String = "LLM_Online_Permit"
End Class

Public Class HmiSettings
    ' Default FactoryTalk View ME runtime (.MER) or application folder for the hmi_* tools. Relative to this file's folder.
    Public Property File As String = ""
    ' Where the Gfx-MEnn.xsd display schemas are. Blank = the FactoryTalk View install folder.
    Public Property SchemaDir As String = ""
End Class

Public Class BridgeConfig
    Public Property Plc As New PlcSettings()
    Public Property ExchangeDir As String = ""
    Public Property Mode As String = "open"
    Public Property RequireArmed As Boolean = True
    Public Property ArmTag As String = "LLM_Active"
    Public Property HeartbeatTag As String = "LLM_Heartbeat"
    Public Property HeartbeatMs As Integer = 500
    ' Lease: the PLC heartbeat only runs while a client holds a lease. No lease -> PLC disarms itself.
    Public Property RequireLease As Boolean = True
    Public Property LeaseTtlS As Integer = 120
    Public Property LeaseMaxS As Integer = 600
    Public Property Mcp As New McpSettings()
    Public Property Emulator As New EmulatorSettings()
    Public Property Project As New ProjectSettings()
    Public Property Studio5000 As New Studio5000Settings()
    Public Property Hmi As New HmiSettings()
    Public Property LockedAllow As New List(Of String) From {"^LLM_"}
    Public Property Blocklist As New List(Of String) From {
        "(?i):[OIC](\.|\[|$)",
        "(?i)^o_",
        "(?i)safety",
        "(?i)^LLM_(Enable|Active|Heartbeat|Online_Permit)",
        "(?i)^HMI_PB_LLM_"
    }

    Private Shared Function ReadOptions() As JsonSerializerOptions
        Return New JsonSerializerOptions With {
            .PropertyNameCaseInsensitive = True,
            .ReadCommentHandling = JsonCommentHandling.Skip,
            .AllowTrailingCommas = True
        }
    End Function

    ' The file as written: nothing filled in or corrected. Used by the settings editor.
    Public Shared Function LoadRaw(file As String) As BridgeConfig
        Return JsonSerializer.Deserialize(Of BridgeConfig)(IO.File.ReadAllText(file), ReadOptions())
    End Function

    Public Shared Function Load(file As String) As BridgeConfig
        Dim cfg As BridgeConfig
        If IO.File.Exists(file) Then
            cfg = LoadRaw(file)
        Else
            cfg = New BridgeConfig()
            IO.File.WriteAllText(file, cfg.Render())
        End If
        If String.IsNullOrWhiteSpace(cfg.ExchangeDir) Then
            cfg.ExchangeDir = IO.Path.GetDirectoryName(IO.Path.GetFullPath(file))
        End If
        If cfg.LeaseTtlS < 5 Then cfg.LeaseTtlS = 5
        If cfg.LeaseMaxS < cfg.LeaseTtlS Then cfg.LeaseMaxS = cfg.LeaseTtlS
        Return cfg
    End Function

    Private Shared Function Q(s As String) As String
        Return JsonSerializer.Serialize(If(s, ""), New JsonSerializerOptions With {.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})
    End Function

    Private Shared Function B(v As Boolean) As String
        Return If(v, "true", "false")
    End Function

    Private Shared Function Arr(l As List(Of String), indent As String) As String
        If l Is Nothing OrElse l.Count = 0 Then Return "[]"
        If indent Is Nothing Then Return "[ " & String.Join(", ", l.Select(Function(x) Q(x))) & " ]"
        Return "[" & vbCrLf & String.Join("," & vbCrLf, l.Select(Function(x) indent & Q(x))) & vbCrLf & "  ]"
    End Function

    ' bridge.json text with the standard comments. What the settings editor and a first start write.
    Public Function Render() As String
        Dim sb As New System.Text.StringBuilder()
        sb.AppendLine("{")
        sb.AppendLine("  // PlcBridge config. exchangeDir blank = the folder this file is in. Restart the bridge after a change.")
        sb.AppendLine("  ""plc"": { ""gateway"": " & Q(Plc.Gateway) & ", ""path"": " & Q(Plc.Path) & ", ""timeoutMs"": " & Plc.TimeoutMs.ToString() & " },")
        sb.AppendLine("  ""exchangeDir"": " & Q(ExchangeDir) & ",")
        sb.AppendLine("  // open = any tag not on the blocklist; locked = only lockedAllow")
        sb.AppendLine("  ""mode"": " & Q(Mode) & ",")
        sb.AppendLine("  ""requireArmed"": " & B(RequireArmed) & ",")
        sb.AppendLine("  ""armTag"": " & Q(ArmTag) & ",")
        sb.AppendLine("  ""heartbeatTag"": " & Q(HeartbeatTag) & ",")
        sb.AppendLine("  ""heartbeatMs"": " & HeartbeatMs.ToString() & ",")
        sb.AppendLine("  // Lease: the heartbeat only runs while a client holds a lease. leaseTtlS = seconds without a call before it lapses.")
        sb.AppendLine("  ""requireLease"": " & B(RequireLease) & ",")
        sb.AppendLine("  ""leaseTtlS"": " & LeaseTtlS.ToString() & ",")
        sb.AppendLine("  ""leaseMaxS"": " & LeaseMaxS.ToString() & ",")
        sb.AppendLine("  // MCP endpoint on localhost. token blank = no auth; set one and clients must send ""Authorization: Bearer <token>"".")
        sb.AppendLine("  ""mcp"": { ""enabled"": " & B(Mcp.Enabled) & ", ""port"": " & Mcp.Port.ToString() & ", ""token"": " & Q(Mcp.Token) & " },")
        sb.AppendLine("  // Emulator: enabled = no real PLC; the bridge runs the logic from an L5X export itself. l5x is relative to this file's folder.")
        sb.AppendLine("  ""emulator"": { ""enabled"": " & B(Emulator.Enabled) & ", ""l5x"": " & Q(Emulator.L5x) & ", ""scanMs"": " & Emulator.ScanMs.ToString() & ", ""models"": " & B(Emulator.Models) & " },")
        sb.AppendLine("  // Offline project tools read this export (blank = emulator.l5x). Path relative to this file's folder.")
        sb.AppendLine("  ""project"": { ""l5x"": " & Q(Project.L5x) & " },")
        sb.AppendLine("  // Studio 5000 tools (Logix Designer SDK). roots = folders they may use; empty = this file's parent folder.")
        sb.AppendLine("  // allowOnline = online status, upload, download and mode change. Download and mode change always ask a person at this PC.")
        sb.AppendLine("  // permitTag = BOOL a person sets at the machine (HMI button). Download and mode change are refused while it is 0.")
        sb.AppendLine("  ""studio5000"": { ""helper"": " & Q(Studio5000.Helper) & ", ""roots"": " & Arr(Studio5000.Roots, Nothing) & ", ""timeoutS"": " & Studio5000.TimeoutS.ToString() &
                      ", ""allowOnline"": " & B(Studio5000.AllowOnline) & ", ""approvalTimeoutS"": " & Studio5000.ApprovalTimeoutS.ToString() & ", ""permitTag"": " & Q(Studio5000.PermitTag) & " },")
        sb.AppendLine("  // FactoryTalk View ME file tools. file = default .MER or application folder; schemaDir = folder with Gfx-MEnn.xsd (blank = View Studio install).")
        sb.AppendLine("  ""hmi"": { ""file"": " & Q(Hmi.File) & ", ""schemaDir"": " & Q(Hmi.SchemaDir) & " },")
        sb.AppendLine("  ""lockedAllow"": " & Arr(LockedAllow, Nothing) & ",")
        sb.AppendLine("  // Tags the bridge never writes, whatever the mode (regular expressions).")
        sb.AppendLine("  ""blocklist"": " & Arr(Blocklist, "    "))
        sb.AppendLine("}")
        Return sb.ToString()
    End Function
End Class

Module Program
    Public Const Version As String = "2.10.2"

    Function Main(args As String()) As Integer
        Dim exitAfter = 0
        Dim rest As New List(Of String)
        For i = 0 To args.Length - 1
            If args(i) = "--exit-after" AndAlso i + 1 < args.Length Then
                Integer.TryParse(args(i + 1), exitAfter)
                i += 1
            Else
                rest.Add(args(i))
            End If
        Next
        ' --approval-demo [result file]: show the approval dialog with sample text and report what was answered. Touches nothing.
        If rest.Count > 0 AndAlso rest(0) = "--approval-demo" Then
            Dim msg = "PlcBridge was asked to DOWNLOAD a project to a controller." & vbCrLf & vbCrLf &
                      "Target:    AB_ETHIP-1\192.168.1.10" & vbCrLf & "Project:   DEMO_ONLY.ACD" & vbCrLf & "           saved 2026-01-01 00:00:00" & vbCrLf &
                      "Mode now:  Run" & vbCrLf & "           THE CONTROLLER WILL BE PUT IN PROGRAM MODE (machine stops)." & vbCrLf &
                      "After:     the program in the controller is replaced; it is not returned to Run." & vbCrLf & vbCrLf &
                      "THIS IS A DEMO. Nothing happens whatever you answer."
            Dim o = Approval.Ask("PlcBridge: approve download? (DEMO)", msg, "192.168.1.10", 25)
            Dim line = "approved=" & o.Approved.ToString() & " method=" & o.Method & " detail=" & o.Detail
            Console.WriteLine(line)
            If rest.Count > 1 Then File.WriteAllText(rest(1), line & vbCrLf)
            Return 0
        End If
        ' --mcp-stdio <url> [token]: stdio MCP server that relays to a running bridge (for clients that start local servers as a program).
        If rest.Count > 1 AndAlso rest(0) = "--mcp-stdio" Then
            Return StdioProxy.Run(rest(1), If(rest.Count > 2, rest(2), Nothing))
        End If
        ' --config-rewrite <in> <out>: read a bridge.json and write it back in the standard layout (what the window's settings editor does).
        If rest.Count > 2 AndAlso rest(0) = "--config-rewrite" Then
            File.WriteAllText(rest(2), BridgeConfig.LoadRaw(rest(1)).Render())
            Return 0
        End If
        Dim cfgPath = If(rest.Count > 0, rest(0), IO.Path.Combine(AppContext.BaseDirectory, "bridge.json"))
        Dim cfg As BridgeConfig
        Try
            cfg = BridgeConfig.Load(cfgPath)
        Catch ex As Exception
            Console.Error.WriteLine("Config error (" & cfgPath & "): " & ex.Message)
            Return 2
        End Try
        Dim b As Bridge
        Try
            b = New Bridge(cfg)
        Catch ex As Exception
            Console.Error.WriteLine("Startup error: " & ex.Message)
            Return 2
        End Try
        Dim mcp As McpServer = Nothing
        If cfg.Mcp.Enabled Then
            mcp = New McpServer(b, cfg.Mcp)
            Try
                mcp.Start()
            Catch ex As Exception
                b.Log("MCP endpoint failed to start on port " & cfg.Mcp.Port.ToString() & ": " & ex.Message & "  (mailbox still works)")
                mcp = Nothing
            End Try
        End If
        AddHandler Console.CancelKeyPress, Sub(s, e)
                                               e.Cancel = True
                                               b.StopBridge()
                                           End Sub
        If exitAfter > 0 Then
            Dim tmr As New Threading.Thread(Sub()
                                                Threading.Thread.Sleep(exitAfter * 1000)
                                                b.StopBridge()
                                            End Sub) With {.IsBackground = True}
            tmr.Start()
        End If
        b.Run()
        If mcp IsNot Nothing Then mcp.StopServer()
        Return 0
    End Function
End Module
