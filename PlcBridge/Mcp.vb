Option Strict Off
Option Infer On

Imports System.IO
Imports System.Net
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Threading

' MCP endpoint (Streamable HTTP, JSON responses only) on localhost. Tools map 1:1 to Bridge.Execute ops.
' Serves both protocol eras on one endpoint:
'   modern  2026-07-28  - stateless, per-request _meta + MCP-Protocol-Version / Mcp-Method / Mcp-Name headers
'   legacy  2025-03-26 .. 2025-11-25 - initialize handshake (no session id is issued; none is needed)
' Cross-call state is the lease id, passed as an ordinary tool argument.
Public Class McpServer
    Private Const Modern As String = "2026-07-28"
    Private Shared ReadOnly Legacy As String() = {"2025-11-25", "2025-06-18", "2025-03-26"}
    Private Const VerKey As String = "io.modelcontextprotocol/protocolVersion"
    Private Const InfoKey As String = "io.modelcontextprotocol/serverInfo"
    Private Const MaxBody As Integer = 1024 * 1024

    Private Const ErrParse As Integer = -32700
    Private Const ErrInvalidRequest As Integer = -32600
    Private Const ErrMethodNotFound As Integer = -32601
    Private Const ErrInvalidParams As Integer = -32602
    Private Const ErrHeaderMismatch As Integer = -32020
    Private Const ErrUnsupportedVersion As Integer = -32022

    Private Const Instructions As String =
        "PlcBridge gives live read/write access to one Rockwell Logix PLC on a test bench. " &
        "Start with status and journal_read. Reads need nothing. Before any write: lease_acquire, then a person at the machine must set LLM_Enable; " &
        "pass the lease id on every call (each call renews it). If the lease lapses the PLC disarms and a person must re-arm. " &
        "Never write while a machine fault is active unless the person at the machine approves. " &
        "s5k_download and s5k_set_mode have NO permit and NO approval dialog (v2.11): they act as soon as you call them. Call them only when the person has just told you, in this conversation, that the machine is safe. " &
        "Before you finish: revert what you changed unless told to keep it, journal_add a summary, then lease_release. " &
        "Tag tools cannot change PLC logic; logic changes go through the s5k_ tools as a new .ACD."

    Private Shared ReadOnly ToolOps As New Dictionary(Of String, String) From {
        {"status", "status"}, {"read_tags", "read"}, {"list_tags", "list"}, {"write_tags", "write"},
        {"revert", "revert"}, {"watch_start", "watch"}, {"watch_get", "watch_get"},
        {"journal_read", "journal_read"}, {"journal_add", "journal_add"},
        {"lease_acquire", "lease_acquire"}, {"lease_renew", "lease_renew"}, {"lease_release", "lease_release"},
        {"sim_status", "sim_status"}, {"sim_set", "sim_set"}, {"sim_module", "sim_module"},
        {"project_outline", "project_outline"}, {"get_routine", "get_routine"}, {"find_logic", "find_logic"}, {"describe_tag", "describe_tag"},
        {"gate_inspect", "gate_inspect"}, {"gate_generate", "gate_generate"}, {"hmi_outline", "hmi_outline"}, {"hmi_tags", "hmi_tags"}, {"hmi_check", "hmi_check"}, {"hmi_xml_check", "hmi_xml_check"}, {"hmi_xml_save", "hmi_xml_save"},
        {"s5k_online_status", "s5k_online_status"}, {"s5k_upload", "s5k_upload"}, {"s5k_download", "s5k_download"}, {"s5k_set_mode", "s5k_set_mode"},
        {"s5k_info", "s5k_info"}, {"s5k_export_l5x", "s5k_export"}, {"s5k_partial_export", "s5k_partial_export"}, {"s5k_partial_import", "s5k_partial_import"}
    }

    Private Const ProjectToolsJson As String = "
[
 {'name':'project_outline','description':'Offline, from the L5X export: controller, tasks, programs with their routines, add-on instructions, data types, modules. Shows which export file is loaded and when it was saved; the running controller may be newer.',
  'inputSchema':{'type':'object','properties':{}}},
 {'name':'get_routine','description':'Offline: the rungs (with comments) or structured-text lines of one routine from the L5X export.',
  'inputSchema':{'type':'object','required':['routine'],'properties':{
    'routine':{'type':'string'},'program':{'type':'string','description':'Program or add-on instruction name; needed only when the routine name is not unique.'},
    'from':{'type':'integer','minimum':0,'description':'Line offset. Default 0.'},'count':{'type':'integer','minimum':1,'maximum':400,'description':'Default 60.'}}}},
 {'name':'find_logic','description':'Offline: regex search over every rung and ST line in the L5X export. Returns program/routine, rung number, text and comment.',
  'inputSchema':{'type':'object','required':['pattern'],'properties':{
    'pattern':{'type':'string'},'program':{'type':'string'},'comments':{'type':'boolean','description':'Also search rung comments.'},
    'limit':{'type':'integer','minimum':1,'description':'Default 40.'}}}},
 {'name':'describe_tag','description':'Offline: a tag from the L5X export with its type, description, alias target, aliases pointing at it, and a cross-reference of the rungs and ST lines that write it and read it. Use before writing a tag to see what else drives it.',
  'inputSchema':{'type':'object','required':['name'],'properties':{'name':{'type':'string'},'limit':{'type':'integer','minimum':1,'description':'Max lines per list. Default 40.'}}}},
 {'name':'s5k_online_status','description':'Studio 5000, online, read only: controller mode at a communications path, and whether a project can go online with it (it must match what is in the controller). Changes nothing. About a minute. Off unless studio5000.allowOnline is set.',
  'inputSchema':{'type':'object','required':['acd'],'properties':{'acd':{'type':'string'},
    'comm_path':{'type':'string','description':'As shown in Studio 5000, e.g. AB_ETHIP-1\\192.168.1.10. Omit to use the path saved in the project.'},
    'go_online':{'type':'boolean','description':'Default true. false = only read the mode.'}}}},
 {'name':'s5k_upload','description':'Studio 5000, online, read only for the controller: upload what is running into a NEW .ACD (save_as must not exist). Use it to get the real program before comparing or changing anything.',
  'inputSchema':{'type':'object','required':['comm_path','save_as'],'properties':{'comm_path':{'type':'string'},'save_as':{'type':'string'}}}},
 {'name':'s5k_download','description':'Studio 5000, online: DOWNLOAD a project to a controller. This replaces the running program. NOTHING GUARDS IT (v2.11: no machine permit, no approval dialog): it runs as soon as you call it. Before calling, ask the person whether the machine is safe and wait for a yes. Needs Program mode: without stop_controller it refuses when the controller is running. The controller is left in Program; use s5k_set_mode to return it to Run. Only call it when the user asked for a download in this conversation.',
  'inputSchema':{'type':'object','required':['acd'],'properties':{'acd':{'type':'string'},'comm_path':{'type':'string'},
    'stop_controller':{'type':'boolean','description':'Allow putting a running controller in Program mode first (the machine stops).'}}}},
 {'name':'s5k_set_mode','description':'Studio 5000, online: change controller mode (Run, Program, Test). Starts or stops the machine. NOTHING GUARDS IT (v2.11: no machine permit, no approval dialog): before Run, ask the person whether the machine is clear and wait for a yes. The keyswitch must be in REM. Only call it when the user asked for the mode change in this conversation.',
  'inputSchema':{'type':'object','required':['acd','mode'],'properties':{'acd':{'type':'string','description':'Any project whose saved path reaches the controller, or pass comm_path.'},
    'comm_path':{'type':'string'},'mode':{'type':'string','enum':['Run','Program','Test']}}}},
 {'name':'gate_inspect','description':'Gate generator, offline: read a whole-controller L5X and report what a PlcBridge gate needs: controller, programs and their main routines, the suggested program, gate tags already present, and BOOL tags that look like a machine-running signal.',
  'inputSchema':{'type':'object','required':['l5x'],'properties':{'l5x':{'type':'string'}}}},
 {'name':'gate_generate','description':'Gate generator, offline: write DRAFT files a project needs before PlcBridge may write to it: a routine to import (arm, heartbeat watchdog, time limit, machine permit), the JSR rung to add by hand, a FactoryTalk View ME display (arm / disarm / permit), a starting bridge.json and a README. Nothing is imported or downloaded; a person reviews and does that.',
  'inputSchema':{'type':'object','required':['l5x','out_folder'],'properties':{'l5x':{'type':'string'},'out_folder':{'type':'string','description':'New or empty folder.'},
    'program':{'type':'string','description':'Default: first program of the continuous task.'},'routine':{'type':'string','description':'Default B11_LLM_Bridge.'},
    'run_tag':{'type':'string','description':'BOOL that is 1 while the machine runs: blocks the machine permit. See gate_inspect run_tag_candidates; confirm with the person.'},
    'permit_s':{'type':'integer','minimum':10,'maximum':600},'arm_limit_min':{'type':'integer','minimum':1,'maximum':480},
    'hmi_shortcut':{'type':'string','description':'FactoryTalk Linx shortcut name used on the display. Default: controller name.'},
    'gateway':{'type':'string','description':'PLC address for the generated bridge.json.'},'overwrite':{'type':'boolean'}}}},
 {'name':'hmi_outline','description':'FactoryTalk View ME, offline: displays, global objects and alarm setup in a runtime (.MER) or application folder, with how many tag references each has, and the RSLinx shortcuts. file defaults to hmi.file in bridge.json. Reads the file directly; View Studio is not needed.',
  'inputSchema':{'type':'object','properties':{'file':{'type':'string','description':'A .MER, or an application folder containing GFX. Not .APA.'}}}},
 {'name':'hmi_tags','description':'FactoryTalk View ME, offline: the PLC tags an HMI references ([Shortcut]Tag) and which displays use each. Filter by display or by regex on the tag to answer: which screens use this tag.',
  'inputSchema':{'type':'object','properties':{'file':{'type':'string'},'display':{'type':'string','description':'e.g. 10_Manual_Run'},
    'filter':{'type':'string','description':'Case-insensitive regex on [Shortcut]Tag'},'limit':{'type':'integer','minimum':1,'description':'Default 200.'}}}},
 {'name':'hmi_check','description':'FactoryTalk View ME, offline: compares an HMI with the PLC export. Lists HMI tag references whose tag is not in the L5X (broken on the panel), and HMI_ tags in the PLC that no screen references. Run after changing tags on either side.',
  'inputSchema':{'type':'object','properties':{'file':{'type':'string'}}}},
 {'name':'hmi_xml_check','description':'FactoryTalk View ME: check a display XML file before importing it: well-formed, valid against the Gfx-ME schema, duplicate object names, tag references not wrapped in braces, multistateIndicator connection name, and tag references missing from the PLC export.',
  'inputSchema':{'type':'object','required':['file'],'properties':{'file':{'type':'string'}}}},
 {'name':'hmi_xml_save','description':'FactoryTalk View ME: save display XML you have written as <folder>/<name>.xml plus the batch-import wrapper View Studio needs. The XML is checked first and is not saved if the check finds problems (force saves anyway, unless it is not well-formed). Importing it into the application is a manual step in View Studio.',
  'inputSchema':{'type':'object','required':['name','folder','xml'],'properties':{
    'name':{'type':'string','description':'Display name, e.g. 62_Trend'},'folder':{'type':'string'},'xml':{'type':'string','description':'The whole <gfx> document.'},
    'overwrite':{'type':'boolean'},'force':{'type':'boolean'}}}},
 {'name':'s5k_info','description':'Studio 5000: reports the installed Logix Designer SDK version and every operation it offers. Fails with the reason if the SDK or the helper is missing.',
  'inputSchema':{'type':'object','properties':{}}},
 {'name':'s5k_export_l5x','description':'Studio 5000, offline: open an .ACD project and save it as a full .L5X export. Takes a minute or more. The ACD is not changed.',
  'inputSchema':{'type':'object','required':['acd','out'],'properties':{'acd':{'type':'string'},'out':{'type':'string','description':'Path ending in .L5X'},'overwrite':{'type':'boolean'}}}},
 {'name':'s5k_partial_export','description':'Studio 5000, offline: export one component of an .ACD (routine, program, AOI, tag, UDT) to an L5X file, chosen by XPath, e.g. Controller/Programs/Program[@Name=\\'P\\']/Routines/Routine[@Name=\\'R\\'], Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name=\\'A\\'], Controller/Tags/Tag[@Name=\\'T\\'], Controller/DataTypes/DataType[@Name=\\'U\\']. Leaving the name filter off exports all of that kind. The ACD is not changed.',
  'inputSchema':{'type':'object','required':['acd','xpath','out'],'properties':{'acd':{'type':'string'},'xpath':{'type':'string'},'out':{'type':'string'},'overwrite':{'type':'boolean'}}}},
 {'name':'s5k_partial_import','description':'Studio 5000, offline: import a component L5X into a COPY of an .ACD and save the copy under a new name. The source ACD is never modified and nothing is downloaded; a person reviews the new ACD and downloads it. A failed import leaves no copy behind.',
  'inputSchema':{'type':'object','required':['acd','xpath','file','save_as'],'properties':{
    'acd':{'type':'string'},'xpath':{'type':'string','description':'Where the component goes, e.g. Controller/Programs/Program[@Name=\\'P\\']/Routines. Only matters when the file carries no context of its own; a file made by s5k_partial_export does.'},
    'file':{'type':'string','description':'The L5X to import'},'save_as':{'type':'string','description':'New .ACD path; must not exist'},
    'collision':{'type':'string','description':'OverwriteOnColl (default), DiscardOnColl or CancelOnColl.'}}}}
]"

    ' Listed only when the bridge target is the emulator.
    Private Const SimToolsJson As String = "
[
 {'name':'sim_status','description':'Emulator only. What was loaded from the L5X, scan count and time, instructions that are not emulated, runtime errors by rung, and tags the export does not define.',
  'inputSchema':{'type':'object','properties':{}}},
 {'name':'sim_set','description':'Emulator only. Force any tag to a value: field inputs, module data, the LLM_Enable arming bit. Bypasses lease, arming and blocklist because nothing real is connected. The logic may overwrite the value on its next scan.',
  'inputSchema':{'type':'object','required':['sets'],'properties':{
    'sets':{'type':'array','minItems':1,'items':{'type':'object','required':['name','value'],'properties':{'name':{'type':'string'},'value':{}}}}}}},
 {'name':'sim_module','description':'Emulator only. Mark an I/O module online or offline; this is what GSV EntryStatus reports for it.',
  'inputSchema':{'type':'object','required':['name','online'],'properties':{'name':{'type':'string'},'online':{'type':'boolean'}}}}
]"
    Private Const EmuNote As String = "THE TARGET IS AN EMULATOR, NOT A MACHINE: an approximation of the controller running logic from an L5X export, with no real I/O. Check sim_status for what is not emulated before trusting a result. Use sim_set to drive inputs and to set LLM_Enable. "

    ' Single quotes are swapped for double quotes at load. Keep apostrophes out of the text.
    Private Const ToolsJson As String = "
[
 {'name':'status','description':'Bridge and PLC state: comms, armed, lease holder, write mode, undo count. Call this first.',
  'inputSchema':{'type':'object','properties':{}}},
 {'name':'read_tags','description':'Read one or more tags. Controller tags by name, program tags as Program:<program>.<tag>. Base tag types are resolved automatically; UDT members and bits of a member need an explicit type.',
  'inputSchema':{'type':'object','required':['tags'],'properties':{
    'tags':{'type':'array','minItems':1,'items':{'anyOf':[{'type':'string'},{'type':'object','required':['name'],'properties':{
        'name':{'type':'string'},
        'type':{'type':'string','enum':['bool','sint','usint','int','uint','dint','udint','lint','real','lreal','string','raw']},
        'count':{'type':'integer','minimum':1,'description':'Array elements to read starting at the given index.'}}}]}},
    'lease':{'type':'string','description':'Optional. Renews the lease.'}}}},
 {'name':'list_tags','description':'Browse the live tag list from the controller (name, type, array dims).',
  'inputSchema':{'type':'object','properties':{
    'scope':{'type':'string','description':'all (default), controller, or Program:<name>'},
    'filter':{'type':'string','description':'Case-insensitive regex on the tag name.'},
    'refresh':{'type':'boolean','description':'Re-read the tag list from the PLC (use after a download).'},
    'limit':{'type':'integer','minimum':1,'description':'Max tags returned. Default 500.'},
    'lease':{'type':'string'}}}},
 {'name':'write_tags','description':'Write tag values. Needs a lease and the PLC armed (LLM_Active = 1). Blocked: module I/O, output aliases, safety tags, the LLM_ gate tags; in locked mode only LLM_ tags. Each write is read-old, write, read-back, logged, and undoable with revert.',
  'inputSchema':{'type':'object','required':['writes','lease'],'properties':{
    'writes':{'type':'array','minItems':1,'items':{'type':'object','required':['name','value'],'properties':{
        'name':{'type':'string'},
        'value':{'description':'Number, boolean, string, or array for consecutive array elements.'},
        'type':{'type':'string','enum':['bool','sint','usint','int','uint','dint','udint','lint','real','lreal','string']}}}},
    'lease':{'type':'string'}}}},
 {'name':'revert','description':'Restore the values that a write replaced. Give the id from write_tags (revert_with), or all=true to undo every recorded write, newest first. Undo history survives a bridge restart. Needs a lease and the PLC armed.',
  'inputSchema':{'type':'object','required':['lease'],'properties':{
    'request':{'type':'string'},'all':{'type':'boolean'},'lease':{'type':'string'}}}},
 {'name':'watch_start','description':'Log tags to CSV at a fixed interval inside the bridge. Returns at once with a watch id; poll watch_get. A watch started with a lease keeps that lease alive while it runs.',
  'inputSchema':{'type':'object','required':['tags'],'properties':{
    'tags':{'type':'array','minItems':1,'items':{'anyOf':[{'type':'string'},{'type':'object','required':['name'],'properties':{
        'name':{'type':'string'},'type':{'type':'string'},'count':{'type':'integer','minimum':1}}}]}},
    'interval_ms':{'type':'integer','minimum':20,'description':'Default 100.'},
    'duration_s':{'type':'number','maximum':600,'description':'Default 10.'},
    'lease':{'type':'string'}}}},
 {'name':'watch_get','description':'Progress of a watch and, with rows > 0, its last N CSV rows.',
  'inputSchema':{'type':'object','required':['watch'],'properties':{
    'watch':{'type':'string'},'rows':{'type':'integer','minimum':0,'maximum':2000},'lease':{'type':'string'}}}},
 {'name':'journal_read','description':'Read the per-machine journal, newest last: notes from earlier sessions plus automatic entries for leases, writes and reverts. Read it before starting work.',
  'inputSchema':{'type':'object','properties':{
    'n':{'type':'integer','minimum':1,'maximum':500,'description':'Default 20.'},
    'kind':{'type':'string','description':'note, finding, write, revert, lease, bridge'},'lease':{'type':'string'}}}},
 {'name':'journal_add','description':'Add a journal entry: what was tested, what was found, what was left changed, what is still open.',
  'inputSchema':{'type':'object','required':['text'],'properties':{
    'text':{'type':'string'},'kind':{'type':'string','description':'note (default) or finding'},
    'author':{'type':'string'},'lease':{'type':'string'}}}},
 {'name':'lease_acquire','description':'Take the lease. The bridge only sends the PLC heartbeat while a lease is held, so this must come before a person arms LLM_Enable. One holder at a time.',
  'inputSchema':{'type':'object','required':['holder'],'properties':{
    'holder':{'type':'string','description':'Who you are, for the journal and the operator display.'},
    'ttl_s':{'type':'integer','minimum':5,'description':'Seconds without a call before the lease lapses. Default 120.'}}}},
 {'name':'lease_renew','description':'Keep the lease alive without doing anything else. Can also change ttl_s.',
  'inputSchema':{'type':'object','required':['lease'],'properties':{'lease':{'type':'string'},'ttl_s':{'type':'integer','minimum':5}}}},
 {'name':'lease_release','description':'Give up the lease. The heartbeat stops and the PLC disarms within 2 s.',
  'inputSchema':{'type':'object','required':['lease'],'properties':{'lease':{'type':'string'}}}}
]"

    Private ReadOnly _bridge As Bridge
    Private ReadOnly _cfg As McpSettings
    Private ReadOnly _tools As JsonArray
    Private _listener As HttpListener
    Private _run As Boolean = False

    Public Sub New(bridge As Bridge, cfg As McpSettings)
        _bridge = bridge
        _cfg = cfg
        _tools = JsonNode.Parse(ToolsJson.Replace("'"c, """"c)).AsArray()
        For Each t In JsonNode.Parse(ProjectToolsJson.Replace("\\'", "\u0027").Replace("'"c, """"c)).AsArray()
            _tools.Add(t.DeepClone())
        Next
        If bridge.IsEmulator Then
            For Each t In JsonNode.Parse(SimToolsJson.Replace("'"c, """"c)).AsArray()
                _tools.Add(t.DeepClone())
            Next
        End If
    End Sub

    Public Sub Start()
        ' Loopback only. Try both spellings; fall back to localhost alone if the OS refuses 127.0.0.1 without a URL reservation.
        Dim sets = New String()() {
            New String() {"http://127.0.0.1:" & _cfg.Port.ToString() & "/", "http://localhost:" & _cfg.Port.ToString() & "/"},
            New String() {"http://localhost:" & _cfg.Port.ToString() & "/"}
        }
        Dim lastEx As Exception = Nothing
        For Each prefixes In sets
            Dim l As New HttpListener()
            Try
                For Each p In prefixes
                    l.Prefixes.Add(p)
                Next
                l.Start()
                _listener = l
                _bridge.McpUrl = prefixes(prefixes.Length - 1) & "mcp"
                Exit For
            Catch ex As Exception
                lastEx = ex
                Try
                    l.Close()
                Catch
                End Try
            End Try
        Next
        If _listener Is Nothing Then Throw lastEx
        _run = True
        Dim t As New Thread(AddressOf AcceptLoop) With {.IsBackground = True}
        t.Start()
    End Sub

    Public Sub StopServer()
        _run = False
        Try
            _listener.Stop()
        Catch
        End Try
    End Sub

    Private Sub AcceptLoop()
        While _run
            Dim ctx As HttpListenerContext
            Try
                ctx = _listener.GetContext()
            Catch
                If Not _run Then Exit While
                Continue While
            End Try
            ThreadPool.QueueUserWorkItem(Sub(state)
                                             Try
                                                 Handle(ctx)
                                             Catch ex As Exception
                                                 Try
                                                     SendError(ctx, 500, Nothing, ErrInvalidRequest, "internal error: " & ex.Message, Nothing)
                                                 Catch
                                                 End Try
                                             End Try
                                         End Sub)
        End While
    End Sub

    ' ---------------- request handling ----------------
    Private Sub Handle(ctx As HttpListenerContext)
        Dim rq = ctx.Request
        If Not rq.Url.AbsolutePath.TrimEnd("/"c).Equals("/mcp", StringComparison.OrdinalIgnoreCase) Then
            Send(ctx, 404, Nothing)
            Return
        End If
        ' DNS-rebinding guard: a browser page on another site sends its own Origin.
        Dim origin = rq.Headers("Origin")
        If Not String.IsNullOrEmpty(origin) AndAlso Not OriginOk(origin) Then
            SendError(ctx, 403, Nothing, ErrInvalidRequest, "origin not allowed", Nothing)
            Return
        End If
        If Not String.IsNullOrEmpty(_cfg.Token) Then
            Dim auth = rq.Headers("Authorization")
            If auth Is Nothing OrElse Not FixedEquals(auth.Trim(), "Bearer " & _cfg.Token) Then
                ctx.Response.AddHeader("WWW-Authenticate", "Bearer")
                SendError(ctx, 401, Nothing, ErrInvalidRequest, "missing or wrong bearer token", Nothing)
                Return
            End If
        End If
        If rq.HttpMethod <> "POST" Then
            ctx.Response.AddHeader("Allow", "POST")
            Send(ctx, 405, Nothing)
            Return
        End If

        Dim body As JsonNode
        Try
            body = JsonNode.Parse(ReadBody(rq))
        Catch ex As Exception
            SendError(ctx, 400, Nothing, ErrParse, "parse error: " & ex.Message, Nothing)
            Return
        End Try
        If body Is Nothing OrElse Not TypeOf body Is JsonObject Then
            SendError(ctx, 400, Nothing, ErrInvalidRequest, "body must be a single JSON-RPC object (batching is not supported)", Nothing)
            Return
        End If

        Dim idNode = body("id")
        Dim method = S(body("method"))
        If String.IsNullOrEmpty(method) Then
            SendError(ctx, 400, idNode, ErrInvalidRequest, "missing method", Nothing)
            Return
        End If
        Dim prm = TryCast(body("params"), JsonObject)
        Dim meta = If(prm Is Nothing, Nothing, TryCast(prm("_meta"), JsonObject))
        Dim metaVer = If(meta Is Nothing, Nothing, S(meta(VerKey)))
        Dim hdrVer = rq.Headers("MCP-Protocol-Version")
        If hdrVer IsNot Nothing Then hdrVer = hdrVer.Trim()

        ' Which era is this request?
        Dim isModern As Boolean
        If method = "initialize" Then
            isModern = False
        ElseIf metaVer IsNot Nothing OrElse hdrVer = Modern Then
            isModern = True
        ElseIf String.IsNullOrEmpty(hdrVer) OrElse Array.IndexOf(Legacy, hdrVer) >= 0 Then
            isModern = False
        Else
            SendUnsupported(ctx, idNode, hdrVer)
            Return
        End If

        If isModern Then
            If String.IsNullOrEmpty(hdrVer) OrElse metaVer Is Nothing OrElse hdrVer <> metaVer Then
                SendError(ctx, 400, idNode, ErrHeaderMismatch, "Header mismatch: MCP-Protocol-Version header '" & hdrVer & "' does not match _meta protocolVersion '" & metaVer & "'", Nothing)
                Return
            End If
            If metaVer <> Modern Then
                SendUnsupported(ctx, idNode, metaVer)
                Return
            End If
            Dim hm = rq.Headers("Mcp-Method")
            If hm Is Nothing OrElse hm.Trim() <> method Then
                SendError(ctx, 400, idNode, ErrHeaderMismatch, "Header mismatch: Mcp-Method header '" & hm & "' does not match body method '" & method & "'", Nothing)
                Return
            End If
            If method = "tools/call" Then
                Dim hn = DecodeHeader(rq.Headers("Mcp-Name"))
                Dim bn = If(prm Is Nothing, Nothing, S(prm("name")))
                If hn Is Nothing OrElse hn <> bn Then
                    SendError(ctx, 400, idNode, ErrHeaderMismatch, "Header mismatch: Mcp-Name header '" & hn & "' does not match body value '" & bn & "'", Nothing)
                    Return
                End If
            End If
        End If

        ' Notifications get no body.
        If idNode Is Nothing Then
            Send(ctx, 202, Nothing)
            Return
        End If

        Dim result As JsonObject
        Select Case method
            Case "initialize"
                Dim want = If(prm Is Nothing, Nothing, S(prm("protocolVersion")))
                result = New JsonObject From {
                    {"protocolVersion", If(want IsNot Nothing AndAlso Array.IndexOf(Legacy, want) >= 0, want, Legacy(0))},
                    {"capabilities", New JsonObject From {{"tools", New JsonObject From {{"listChanged", False}}}}},
                    {"serverInfo", ServerInfo()},
                    {"instructions", If(_bridge.IsEmulator, EmuNote, "") & Instructions}
                }
            Case "ping"
                result = New JsonObject()
            Case "server/discover"
                Dim vers As New JsonArray()
                vers.Add(Modern)
                For Each v In Legacy
                    vers.Add(v)
                Next
                result = New JsonObject From {
                    {"supportedVersions", vers},
                    {"capabilities", New JsonObject From {{"tools", New JsonObject()}}},
                    {"instructions", If(_bridge.IsEmulator, EmuNote, "") & Instructions},
                    {"ttlMs", 3600000},
                    {"cacheScope", "private"}
                }
            Case "tools/list"
                result = New JsonObject From {{"tools", _tools.DeepClone()}}
                If isModern Then
                    result("ttlMs") = 3600000
                    result("cacheScope") = "private"
                End If
            Case "tools/call"
                Dim name = If(prm Is Nothing, Nothing, S(prm("name")))
                Dim op As String = Nothing
                If name Is Nothing OrElse Not ToolOps.TryGetValue(name, op) Then
                    SendError(ctx, 200, idNode, ErrInvalidParams, "Unknown tool: " & name, Nothing)
                    Return
                End If
                Dim args As JsonNode = New JsonObject()
                If prm("arguments") IsNot Nothing Then
                    If Not TypeOf prm("arguments") Is JsonObject Then
                        SendError(ctx, 200, idNode, ErrInvalidParams, "arguments must be an object", Nothing)
                        Return
                    End If
                    args = prm("arguments").DeepClone()
                End If
                If op = "list" AndAlso args("limit") Is Nothing Then args("limit") = 500
                Dim resp = _bridge.Execute(op, args, _bridge.NewId("m"), "mcp")
                Dim content As New JsonArray()
                content.Add(New JsonObject From {{"type", "text"}, {"text", _bridge.ToJson(resp)}})
                result = New JsonObject From {{"content", content}, {"isError", Not CBool(resp("ok"))}}
            Case Else
                ' Modern: 404 + JSON-RPC error. Legacy: plain JSON-RPC error.
                SendError(ctx, If(isModern, 404, 200), idNode, ErrMethodNotFound, "Method not found: " & method, Nothing)
                Return
        End Select

        If isModern Then
            result("resultType") = "complete"
            result("_meta") = New JsonObject From {{InfoKey, ServerInfo()}}
        End If
        Dim env As New JsonObject From {{"jsonrpc", "2.0"}, {"id", idNode.DeepClone()}, {"result", result}}
        Send(ctx, 200, env.ToJsonString())
    End Sub

    Private Shared Function ServerInfo() As JsonObject
        Return New JsonObject From {{"name", "PlcBridge"}, {"version", Program.Version}}
    End Function

    Private Shared Function S(n As JsonNode) As String
        If n Is Nothing Then Return Nothing
        Dim v As String = Nothing
        If TypeOf n Is JsonValue AndAlso DirectCast(n, JsonValue).TryGetValue(Of String)(v) Then Return v
        Return Nothing
    End Function

    Private Shared Function OriginOk(origin As String) As Boolean
        Dim u As Uri = Nothing
        If Not Uri.TryCreate(origin, UriKind.Absolute, u) Then Return False
        Return u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) OrElse u.Host = "127.0.0.1" OrElse u.Host = "[::1]"
    End Function

    Private Shared Function FixedEquals(a As String, b As String) As Boolean
        Dim x = Encoding.UTF8.GetBytes(a)
        Dim y = Encoding.UTF8.GetBytes(b)
        Return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(x, y)
    End Function

    ' Mcp-Name may arrive as  =?base64?<utf8 base64>?=
    Private Shared Function DecodeHeader(v As String) As String
        If v Is Nothing Then Return Nothing
        v = v.Trim()
        If v.StartsWith("=?base64?") AndAlso v.EndsWith("?=") AndAlso v.Length >= 11 Then
            Try
                Return Encoding.UTF8.GetString(Convert.FromBase64String(v.Substring(9, v.Length - 11)))
            Catch
                Return Nothing
            End Try
        End If
        Return v
    End Function

    Private Shared Function ReadBody(rq As HttpListenerRequest) As String
        If rq.ContentLength64 > MaxBody Then Throw New InvalidDataException("body too large")
        Using ms As New MemoryStream()
            Dim buf(8191) As Byte
            While True
                Dim n = rq.InputStream.Read(buf, 0, buf.Length)
                If n <= 0 Then Exit While
                ms.Write(buf, 0, n)
                If ms.Length > MaxBody Then Throw New InvalidDataException("body too large")
            End While
            Return Encoding.UTF8.GetString(ms.ToArray())
        End Using
    End Function

    Private Sub SendUnsupported(ctx As HttpListenerContext, idNode As JsonNode, requested As String)
        Dim sup As New JsonArray()
        sup.Add(Modern)
        For Each v In Legacy
            sup.Add(v)
        Next
        SendError(ctx, 400, idNode, ErrUnsupportedVersion, "Unsupported protocol version",
                  New JsonObject From {{"supported", sup}, {"requested", requested}})
    End Sub

    Private Sub SendError(ctx As HttpListenerContext, status As Integer, idNode As JsonNode, code As Integer, message As String, data As JsonNode)
        Dim err As New JsonObject From {{"code", code}, {"message", message}}
        If data IsNot Nothing Then err("data") = data
        Dim env As New JsonObject From {{"jsonrpc", "2.0"}}
        If idNode IsNot Nothing Then env("id") = idNode.DeepClone()
        env("error") = err
        Send(ctx, status, env.ToJsonString())
    End Sub

    Private Sub Send(ctx As HttpListenerContext, status As Integer, json As String)
        Dim rs = ctx.Response
        rs.StatusCode = status
        If json Is Nothing Then
            rs.ContentLength64 = 0
        Else
            Dim bytes = Encoding.UTF8.GetBytes(json)
            rs.ContentType = "application/json"
            rs.ContentLength64 = bytes.Length
            rs.OutputStream.Write(bytes, 0, bytes.Length)
        End If
        rs.Close()
    End Sub
End Class
