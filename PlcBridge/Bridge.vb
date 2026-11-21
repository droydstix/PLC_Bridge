Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Text.Json
Imports System.Text.Json.Nodes
Imports System.Text.Json.Serialization
Imports System.Text.RegularExpressions
Imports System.Threading

Public Class WriteRecord
    Public Property Name As String
    Public Property Type As String
    Public Property OldValue As JsonElement
End Class

' One write request = one undo entry. Persisted to state\undo.json so revert survives a restart.
Public Class UndoEntry
    Public Property Id As String
    Public Property Time As String
    Public Property Holder As String
    Public Property Records As New List(Of WriteRecord)
End Class

Public Class UndoState
    Public Property Entries As New List(Of UndoEntry)
End Class

Public Class TagSpec
    Public Property Name As String
    Public Property Type As String
    Public Property Count As Integer = 1
End Class

' A lease is what keeps the PLC heartbeat running. One holder at a time.
Public Class Lease
    Public Property Id As String
    Public Property Holder As String
    Public Property Source As String
    Public Property TtlS As Integer
    Public Property Acquired As DateTime
    Public Property Expires As DateTime
End Class

Public Class WatchState
    Public Property Id As String
    Public Property Csv As String
    Public Property Tags As List(Of String)
    Public Property IntervalMs As Integer
    Public Property DurationS As Double
    Public Property Started As DateTime
    Public Property Samples As Integer
    Public Property ReadErrors As Integer
    Public Property LastError As String = ""
    Public Property Done As Boolean
    Public Property Failed As String = ""
End Class

' Core engine. Every front end (file mailbox, MCP endpoint, later the GUI) calls Execute().
' Ops: status | read | list | write | revert | watch | watch_get |
'      lease_acquire | lease_renew | lease_release | journal_add | journal_read
Public Class Bridge
    Private Const MaxUndo As Integer = 500

    Private ReadOnly _cfg As BridgeConfig
    Private ReadOnly _plc As IPlcClient
    Private ReadOnly _emu As EmuPlc
    Private ReadOnly _inDir As String
    Private ReadOnly _outDir As String
    Private ReadOnly _logDir As String
    Private ReadOnly _stateDir As String
    Private ReadOnly _undoFile As String
    Private ReadOnly _journalFile As String
    Private ReadOnly _blocks As List(Of Regex)
    Private ReadOnly _allow As List(Of Regex)
    Private ReadOnly _undo As New List(Of UndoEntry)
    Private ReadOnly _watchStates As New Dictionary(Of String, WatchState)
    Private ReadOnly _seen As New HashSet(Of String)
    Private ReadOnly _logLock As New Object()
    Private ReadOnly _opLock As New Object()
    Private ReadOnly _leaseLock As New Object()
    Private ReadOnly _s5kLock As New Object()
    Private _index As L5xIndex
    Private _hmi As HmiFile
    Private _hmiStamp As DateTime
    Private ReadOnly _json As New JsonSerializerOptions With {
        .NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    }
    Private _lease As Lease = Nothing
    Private _running As Boolean = True
    Private _hb As Integer = 0
    Private _hbOk As Boolean = False
    Private _beating As Boolean = False
    Private _armed As Object = Nothing
    Private _lastError As String = ""
    Private _watches As Integer = 0
    Private _idSeq As Integer = 0
    Private ReadOnly _started As DateTime = DateTime.Now

    Public Property McpUrl As String = Nothing

    ' For a front end in the same process (the GUI). Raised on whatever thread did the work.
    Public Event Activity(time As DateTime, id As String, source As String, op As String, ok As Boolean, ms As Integer, note As String)
    Public Event Logged(line As String)

    Public ReadOnly Property Config As BridgeConfig
        Get
            Return _cfg
        End Get
    End Property

    Public Function UndoSnapshot() As List(Of UndoEntry)
        SyncLock _undo
            Return New List(Of UndoEntry)(_undo)
        End SyncLock
    End Function

    Public ReadOnly Property IsEmulator As Boolean
        Get
            Return _emu IsNot Nothing
        End Get
    End Property

    Private Function Target() As String
        If _emu Is Nothing Then Return "plc " & _cfg.Plc.Gateway & " " & _cfg.Plc.Path
        Return "EMULATOR " & _emu.Describe()
    End Function

    Public Sub New(cfg As BridgeConfig)
        _cfg = cfg
        If cfg.Emulator IsNot Nothing AndAlso cfg.Emulator.Enabled Then
            Dim l5x = cfg.Emulator.L5x
            If Not Path.IsPathRooted(l5x) Then l5x = Path.Combine(cfg.ExchangeDir, l5x)
            _emu = New EmuPlc(l5x, cfg.Emulator.ScanMs, cfg.Emulator.Models)
            _plc = _emu
        Else
            _plc = New PlcClient(cfg.Plc.Gateway, cfg.Plc.Path, cfg.Plc.TimeoutMs)
        End If
        _inDir = Path.Combine(cfg.ExchangeDir, "in")
        _outDir = Path.Combine(cfg.ExchangeDir, "out")
        _logDir = Path.Combine(cfg.ExchangeDir, "logs")
        _stateDir = Path.Combine(cfg.ExchangeDir, "state")
        _undoFile = Path.Combine(_stateDir, "undo.json")
        _journalFile = Path.Combine(_stateDir, "journal.jsonl")
        _blocks = cfg.Blocklist.Select(Function(p) New Regex(p)).ToList()
        _allow = cfg.LockedAllow.Select(Function(p) New Regex(p)).ToList()
        Directory.CreateDirectory(_inDir)
        Directory.CreateDirectory(_outDir)
        Directory.CreateDirectory(_logDir)
        Directory.CreateDirectory(_stateDir)
        LoadUndo()
    End Sub

    Public Sub StopBridge()
        _running = False
    End Sub

    Public Function NewId(prefix As String) As String
        Return prefix & DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") & "_" & Interlocked.Increment(_idSeq).ToString()
    End Function

    Public Sub Run()
        Log("PlcBridge " & Program.Version & " start  target=" & Target() & "  mode=" & _cfg.Mode &
            "  requireArmed=" & _cfg.RequireArmed.ToString() & "  requireLease=" & _cfg.RequireLease.ToString() &
            "  undo=" & _undo.Count.ToString() & "  dir=" & _cfg.ExchangeDir)
        If McpUrl IsNot Nothing Then Log("MCP endpoint " & McpUrl)
        Journal("bridge", "bridge", "started v" & Program.Version & " target=" & Target() & " mode=" & _cfg.Mode & " undo_entries=" & _undo.Count.ToString())
        Dim hb As New Thread(AddressOf HeartbeatLoop) With {.IsBackground = True}
        hb.Start()
        Dim lastPrune = DateTime.MinValue
        While _running
            Try
                Dim files = Directory.GetFiles(_inDir, "*.json")
                Array.Sort(files, StringComparer.Ordinal)
                For Each f In files
                    HandleFile(f)
                Next
                If (DateTime.Now - lastPrune).TotalMinutes >= 5 Then
                    Prune()
                    lastPrune = DateTime.Now
                End If
            Catch ex As Exception
                Log("loop: " & ex.Message)
            End Try
            Thread.Sleep(50)
        End While
        SyncLock _leaseLock
            If _lease IsNot Nothing Then Journal("bridge", "lease", "lease dropped at shutdown: " & _lease.Holder)
            _lease = Nothing
        End SyncLock
        Journal("bridge", "bridge", "stopped")
        WriteStatus("stopped")
        _plc.Dispose()
        Log("PlcBridge stopped")
    End Sub

    ' ---------------- mailbox front end ----------------
    Private Sub HandleFile(f As String)
        Dim id = Path.GetFileNameWithoutExtension(f)
        If _seen.Contains(id) Then
            Try
                File.Delete(f)
            Catch
            End Try
            Return
        End If
        Dim text As String
        Try
            text = File.ReadAllText(f)
        Catch ex As IOException
            Return ' still being written
        End Try
        _seen.Add(id)
        Try
            File.Delete(f)
        Catch
        End Try

        Dim resp As Dictionary(Of String, Object)
        Try
            Dim req = JsonNode.Parse(text)
            resp = Execute(Str(req, "op"), req, id, "mailbox")
        Catch ex As Exception
            resp = New Dictionary(Of String, Object) From {{"ok", False}, {"error", "bad request: " & ex.Message}, {"id", id}, {"op", ""}}
        End Try
        WriteOut(id, resp)
    End Sub

    ' ---------------- the one entry point ----------------
    Public Function Execute(op As String, req As JsonNode, id As String, source As String) As Dictionary(Of String, Object)
        Dim resp As Dictionary(Of String, Object) = Nothing
        op = If(op, "").Trim().ToLowerInvariant()
        Dim t0 = DateTime.Now
        Try
            If req Is Nothing Then req = New JsonObject()
            If Not TypeOf req Is JsonObject Then Throw New ArgumentException("request must be a JSON object")
            If op.StartsWith("s5k_") Then
                resp = OpS5k(op, req, id)   ' minutes long: must not hold up reads, writes or lease renewals
            Else
            SyncLock _opLock
                Dim ls As Lease = Nothing
                If op <> "status" AndAlso op <> "ping" AndAlso op <> "lease_acquire" AndAlso op <> "lease_release" Then
                    ls = TouchLease(Str(req, "lease"))
                End If
                Select Case op
                    Case "status", "ping" : resp = OpStatus()
                    Case "read" : resp = OpRead(req)
                    Case "list" : resp = OpList(req)
                    Case "write" : resp = OpWrite(req, id, ls)
                    Case "revert" : resp = OpRevert(req, id, ls)
                    Case "watch", "watch_start" : resp = OpWatch(req, id, ls)
                    Case "watch_get" : resp = OpWatchGet(req)
                    Case "lease_acquire" : resp = OpLeaseAcquire(req, source)
                    Case "lease_renew" : resp = OpLeaseRenew(req, ls)
                    Case "lease_release" : resp = OpLeaseRelease(req)
                    Case "journal_add" : resp = OpJournalAdd(req, source, ls)
                    Case "journal_read" : resp = OpJournalRead(req)
                    Case "sim_status", "sim_set", "sim_module" : resp = OpSim(op, req)
                    Case "project_outline" : resp = Index().Outline()
                    Case "get_routine" : resp = Index().Routine(Str(req, "program"), NeedStr(req, "routine"), CInt(Num(req, "from", 0)), CInt(Num(req, "count", 0)))
                    Case "find_logic" : resp = Index().Find(NeedStr(req, "pattern"), Str(req, "program"), CInt(Num(req, "limit", 0)), Flag(req, "comments"))
                    Case "describe_tag" : resp = Index().Describe(NeedStr(req, "name"), CInt(Num(req, "limit", 0)))
                    Case "gate_inspect" : resp = GateGen.Inspect(InRoots(NeedStr(req, "l5x"), "l5x"))
                    Case "gate_generate" : resp = OpGateGenerate(req)
                    Case "hmi_outline" : resp = HmiTools.Outline(Hmi(req))
                    Case "hmi_tags" : resp = HmiTools.Tags(Hmi(req), Str(req, "display"), Str(req, "filter"), CInt(Num(req, "limit", 0)))
                    Case "hmi_check" : resp = HmiTools.Check(Hmi(req), Index())
                    Case "hmi_xml_check" : resp = OpHmiXmlCheck(req)
                    Case "hmi_xml_save" : resp = OpHmiXmlSave(req)
                    Case Else
                        Throw New ArgumentException("unknown op '" & op & "' (status|read|list|write|revert|watch|watch_get|lease_acquire|lease_renew|lease_release|journal_add|journal_read|sim_status|sim_set|sim_module|project_outline|get_routine|find_logic|describe_tag|s5k_info|s5k_export|s5k_partial_export|s5k_partial_import|s5k_online_status|s5k_upload|s5k_download|s5k_set_mode|hmi_outline|hmi_tags|hmi_check|hmi_xml_check|hmi_xml_save|gate_inspect|gate_generate)")
                End Select
            End SyncLock
            End If
            If Not resp.ContainsKey("ok") Then resp("ok") = True
        Catch ex As Exception
            resp = New Dictionary(Of String, Object) From {{"ok", False}, {"error", ex.Message}}
            _lastError = ex.Message
        End Try
        resp("id") = id
        resp("op") = op
        ' The GUI polls status and the journal every second: keep that out of the log and the activity feed.
        Dim quiet = (source = "gui" AndAlso (op = "status" OrElse op = "journal_read"))
        If Not quiet Then
            Log(id & " " & source & " " & op & " ok=" & resp("ok").ToString())
            Try
                Dim note = ""
                If Not CBool(resp("ok")) AndAlso resp.ContainsKey("error") AndAlso resp("error") IsNot Nothing Then note = resp("error").ToString()
                RaiseEvent Activity(t0, id, source, op, CBool(resp("ok")), CInt((DateTime.Now - t0).TotalMilliseconds), note)
            Catch
            End Try
        End If
        Return resp
    End Function

    ' ---------------- json helpers ----------------
    Private Shared Function Str(n As JsonNode, key As String) As String
        If n Is Nothing OrElse Not TypeOf n Is JsonObject Then Return Nothing
        Dim v = n(key)
        If v Is Nothing Then Return Nothing
        Dim s As String = Nothing
        If TypeOf v Is JsonValue AndAlso DirectCast(v, JsonValue).TryGetValue(Of String)(s) Then Return s
        Return v.ToJsonString()
    End Function

    Private Shared Function Num(n As JsonNode, key As String, dflt As Double) As Double
        Dim s = Str(n, key)
        If String.IsNullOrWhiteSpace(s) Then Return dflt
        Dim d As Double
        If Double.TryParse(s, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture, d) Then Return d
        Throw New ArgumentException("'" & key & "' must be a number")
    End Function

    Private Shared Function Flag(n As JsonNode, key As String) As Boolean
        Dim s = Str(n, key)
        If s Is Nothing Then Return False
        s = s.Trim().ToLowerInvariant()
        Return s = "true" OrElse s = "1"
    End Function

    Private Shared Function ToElement(n As JsonNode) As JsonElement
        If n Is Nothing Then Throw New ArgumentException("'value' missing")
        Using doc = JsonDocument.Parse(n.ToJsonString())
            Return doc.RootElement.Clone()
        End Using
    End Function

    Private Shared Function ParseSpecs(node As JsonNode) As List(Of TagSpec)
        If node Is Nothing Then Throw New ArgumentException("'tags' missing")
        Dim list As New List(Of TagSpec)
        Dim items As IEnumerable(Of JsonNode)
        If TypeOf node Is JsonArray Then
            items = node.AsArray()
        Else
            items = {node}
        End If
        For Each n In items
            If TypeOf n Is JsonValue Then
                list.Add(New TagSpec With {.Name = n.GetValue(Of String)()})
            Else
                Dim o = n.AsObject()
                Dim s As New TagSpec With {.Name = o("name").GetValue(Of String)()}
                If o("type") IsNot Nothing Then s.Type = o("type").GetValue(Of String)()
                If o("count") IsNot Nothing Then s.Count = CInt(Num(o, "count", 1))
                list.Add(s)
            End If
        Next
        If list.Count = 0 Then Throw New ArgumentException("'tags' is empty")
        Return list
    End Function

    ' ---------------- lease ----------------
    ' Current lease, or Nothing. Expires it here so every caller sees the same truth.
    Private Function ActiveLease() As Lease
        SyncLock _leaseLock
            If _lease IsNot Nothing AndAlso DateTime.UtcNow >= _lease.Expires Then
                Dim old = _lease
                _lease = Nothing
                Log("lease expired: " & old.Holder & " (" & old.Id & ") - heartbeat stops, PLC will disarm")
                Journal("bridge", "lease", "lease expired: " & old.Holder & " (" & old.Id & "); heartbeat stopped")
            End If
            Return _lease
        End SyncLock
    End Function

    ' Validates and renews. No id -> Nothing. Bad id -> error, so the caller learns at once that it lost the lease.
    Private Function TouchLease(leaseId As String) As Lease
        If String.IsNullOrWhiteSpace(leaseId) Then Return Nothing
        SyncLock _leaseLock
            Dim cur = ActiveLease()
            If cur Is Nothing OrElse cur.Id <> leaseId Then
                Throw New InvalidOperationException("lease '" & leaseId & "' is not valid (expired, released or replaced) - call lease_acquire, then have a person re-arm LLM_Enable")
            End If
            cur.Expires = DateTime.UtcNow.AddSeconds(cur.TtlS)
            Return cur
        End SyncLock
    End Function

    Private Sub RequireLease(ls As Lease, what As String)
        If Not _cfg.RequireLease Then Return
        If ls Is Nothing Then
            Throw New InvalidOperationException(what & " needs a lease: call lease_acquire and pass its id as ""lease"". The PLC heartbeat only runs while a lease is held.")
        End If
    End Sub

    Private Function LeaseInfo(l As Lease) As Dictionary(Of String, Object)
        If l Is Nothing Then Return Nothing
        Return New Dictionary(Of String, Object) From {
            {"holder", l.Holder}, {"source", l.Source}, {"ttl_s", l.TtlS},
            {"expires_in_s", Math.Max(0, CInt((l.Expires - DateTime.UtcNow).TotalSeconds))},
            {"held_s", CInt((DateTime.UtcNow - l.Acquired).TotalSeconds)}
        }
    End Function

    Private Function ClampTtl(req As JsonNode, dflt As Integer) As Integer
        Dim t = CInt(Num(req, "ttl_s", dflt))
        Return Math.Min(Math.Max(t, 5), _cfg.LeaseMaxS)
    End Function

    Private Function OpLeaseAcquire(req As JsonNode, source As String) As Dictionary(Of String, Object)
        Dim holder = Str(req, "holder")
        If String.IsNullOrWhiteSpace(holder) Then holder = source
        Dim ttl = ClampTtl(req, _cfg.LeaseTtlS)
        Dim l As Lease
        SyncLock _leaseLock
            Dim cur = ActiveLease()
            If cur IsNot Nothing AndAlso Not cur.Holder.Equals(holder, StringComparison.OrdinalIgnoreCase) Then
                Throw New InvalidOperationException("lease is held by '" & cur.Holder & "' (expires in " &
                    Math.Max(0, CInt((cur.Expires - DateTime.UtcNow).TotalSeconds)).ToString() & " s if not renewed)")
            End If
            l = New Lease With {
                .Id = "L" & Guid.NewGuid().ToString("N").Substring(0, 10),
                .Holder = holder, .Source = source, .TtlS = ttl,
                .Acquired = DateTime.UtcNow, .Expires = DateTime.UtcNow.AddSeconds(ttl)
            }
            _lease = l
        End SyncLock
        Journal(holder, "lease", "lease acquired (" & l.Id & ", ttl " & ttl.ToString() & " s, via " & source & ")")
        Return New Dictionary(Of String, Object) From {
            {"lease", l.Id}, {"holder", holder}, {"ttl_s", ttl}, {"armed", _armed},
            {"note", "Pass this id as ""lease"" on every call; each call renews it. If it lapses the heartbeat stops and the PLC unlatches LLM_Enable within 2 s - a person must re-arm."}
        }
    End Function

    Private Function OpLeaseRenew(req As JsonNode, ls As Lease) As Dictionary(Of String, Object)
        If ls Is Nothing Then Throw New ArgumentException("'lease' missing")
        If req("ttl_s") IsNot Nothing Then
            SyncLock _leaseLock
                ls.TtlS = ClampTtl(req, ls.TtlS)
                ls.Expires = DateTime.UtcNow.AddSeconds(ls.TtlS)
            End SyncLock
        End If
        Return New Dictionary(Of String, Object) From {{"lease", ls.Id}, {"ttl_s", ls.TtlS}, {"expires_in_s", ls.TtlS}, {"armed", _armed}}
    End Function

    Private Function OpLeaseRelease(req As JsonNode) As Dictionary(Of String, Object)
        Dim leaseId = Str(req, "lease")
        SyncLock _leaseLock
            Dim cur = ActiveLease()
            If cur Is Nothing Then Return New Dictionary(Of String, Object) From {{"released", False}, {"note", "no active lease"}}
            If cur.Id <> leaseId Then Throw New InvalidOperationException("'lease' does not match the active lease (held by '" & cur.Holder & "')")
            _lease = Nothing
            Journal(cur.Holder, "lease", "lease released (" & cur.Id & "); heartbeat stopped")
        End SyncLock
        Return New Dictionary(Of String, Object) From {{"released", True}, {"note", "heartbeat stopped; PLC disarms within 2 s"}}
    End Function

    ' Operator kill switch (GUI / console): drop whatever lease exists.
    Public Sub DropLease(why As String)
        SyncLock _leaseLock
            If _lease Is Nothing Then Return
            Journal("bridge", "lease", "lease dropped (" & why & "): " & _lease.Holder)
            _lease = Nothing
        End SyncLock
    End Sub

    ' ---------------- ops ----------------
    Private Function OpStatus() As Dictionary(Of String, Object)
        Dim ids As List(Of String)
        Dim n As Integer
        SyncLock _undo
            n = _undo.Count
            ids = _undo.Skip(Math.Max(0, n - 20)).Select(Function(u) u.Id).ToList()
        End SyncLock
        Return New Dictionary(Of String, Object) From {
            {"version", Program.Version},
            {"plc", _cfg.Plc.Gateway & " " & _cfg.Plc.Path},
            {"target", Target()},
            {"emulator", _emu IsNot Nothing},
            {"mode", _cfg.Mode},
            {"require_armed", _cfg.RequireArmed},
            {"require_lease", _cfg.RequireLease},
            {"lease", LeaseInfo(ActiveLease())},
            {"heartbeat_running", _beating},
            {"heartbeat_ok", _hbOk},
            {"heartbeat", _hb},
            {"armed", _armed},
            {"watches_running", _watches},
            {"undo_count", n},
            {"undo_requests", ids},
            {"mcp", McpUrl},
            {"last_error", _lastError},
            {"up_s", CInt((DateTime.Now - _started).TotalSeconds)}
        }
    End Function

    Private Function OpRead(req As JsonNode) As Dictionary(Of String, Object)
        Dim results As New List(Of Object)
        Dim allOk = True
        For Each s In ParseSpecs(req("tags"))
            Dim r As New Dictionary(Of String, Object) From {{"name", s.Name}}
            Try
                Dim tp = _plc.ResolveType(s.Name, s.Type)
                r("type") = tp
                r("value") = _plc.Read(s.Name, tp, s.Count)
            Catch ex As Exception
                r("error") = ex.Message
                allOk = False
            End Try
            results.Add(r)
        Next
        Return New Dictionary(Of String, Object) From {{"ok", allOk}, {"values", results}}
    End Function

    Private Function OpList(req As JsonNode) As Dictionary(Of String, Object)
        Dim refresh = Flag(req, "refresh")
        Dim scope = If(Str(req, "scope"), "all")
        Dim filt = Str(req, "filter")
        Dim limit = CInt(Num(req, "limit", 0))
        Dim rx = If(String.IsNullOrEmpty(filt), Nothing, New Regex(filt, RegexOptions.IgnoreCase))
        Dim all = _plc.Browse(refresh)
        Dim sel = all.Where(Function(t)
                                If scope.Equals("controller", StringComparison.OrdinalIgnoreCase) Then
                                    If t.Name.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) Then Return False
                                ElseIf Not scope.Equals("all", StringComparison.OrdinalIgnoreCase) Then
                                    If Not t.Name.StartsWith(scope & ".", StringComparison.OrdinalIgnoreCase) Then Return False
                                End If
                                Return rx Is Nothing OrElse rx.IsMatch(t.Name)
                            End Function).
                      OrderBy(Function(t) t.Name, StringComparer.OrdinalIgnoreCase).
                      Select(Function(t) CObj(New Dictionary(Of String, Object) From {{"name", t.Name}, {"type", t.Kind}, {"dims", t.Dims}})).
                      ToList()
        Dim total = sel.Count
        Dim resp As New Dictionary(Of String, Object) From {{"count", total}}
        If limit > 0 AndAlso total > limit Then
            sel = sel.Take(limit).ToList()
            resp("truncated") = True
            resp("returned") = limit
        End If
        resp("tags") = sel
        Return resp
    End Function

    Private Function Blocked(nm As String) As String
        For Each rx In _blocks
            If rx.IsMatch(nm) Then Return "blocklist " & rx.ToString()
        Next
        If _cfg.Mode.Equals("locked", StringComparison.OrdinalIgnoreCase) Then
            If Not _allow.Any(Function(a) a.IsMatch(nm)) Then Return "locked mode - only " & String.Join(" ", _cfg.LockedAllow)
        End If
        Return Nothing
    End Function

    Private Sub CheckArmed()
        If Not _cfg.RequireArmed Then Return
        Dim armed As Boolean
        Try
            armed = _plc.ReadBool(_cfg.ArmTag)
        Catch ex As Exception
            Throw New InvalidOperationException("cannot read " & _cfg.ArmTag & " (LLM routine imported?): " & ex.Message)
        End Try
        If Not armed Then Throw New InvalidOperationException(_cfg.ArmTag & " = 0 - a person must set LLM_Enable (while a lease is held, so the heartbeat is running)")
    End Sub

    Private Function OpWrite(req As JsonNode, id As String, ls As Lease) As Dictionary(Of String, Object)
        Dim arr = req("writes")
        If arr Is Nothing OrElse Not TypeOf arr Is JsonArray Then Throw New ArgumentException("'writes' missing: [{""name"":..,""value"":..,""type"":..}]")
        Dim items = arr.AsArray().ToList()
        If items.Count = 0 Then Throw New ArgumentException("'writes' is empty")
        For Each w In items
            Dim nm = Str(w, "name")
            If String.IsNullOrWhiteSpace(nm) Then Throw New ArgumentException("write without ""name""")
            Dim why = Blocked(nm)
            If why IsNot Nothing Then Throw New InvalidOperationException("blocked " & nm & ": " & why)
        Next
        RequireLease(ls, "write")
        CheckArmed()

        Dim holder = If(ls Is Nothing, "", ls.Holder)
        Dim entry As New UndoEntry With {.Id = id, .Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), .Holder = holder}
        Dim results As New List(Of Object)
        Dim notes As New List(Of String)
        Dim allOk = True
        For Each w In items
            Dim nm = Str(w, "name")
            Dim r As New Dictionary(Of String, Object) From {{"name", nm}}
            Dim raw = If(w("value") Is Nothing, "", w("value").ToJsonString())
            Try
                Dim tp = _plc.ResolveType(nm, Str(w, "type"))
                If tp = "raw" Then Throw New ArgumentException("structure - write its members with an explicit type")
                Dim val = ToElement(w("value"))
                Dim oldV As Object = Nothing
                Dim rb = _plc.Write(nm, tp, val, oldV)
                r("type") = tp
                r("old") = oldV
                r("new") = rb
                entry.Records.Add(New WriteRecord With {.Name = nm, .Type = tp, .OldValue = JsonSerializer.SerializeToElement(oldV, _json)})
                notes.Add(nm & " " & JsonSerializer.Serialize(oldV, _json) & "->" & JsonSerializer.Serialize(rb, _json))
                Audit(id, nm, tp, oldV, raw, rb, "ok")
            Catch ex As Exception
                r("error") = ex.Message
                allOk = False
                Audit(id, nm, "", Nothing, raw, Nothing, "ERROR " & ex.Message)
            End Try
            results.Add(r)
        Next
        If entry.Records.Count > 0 Then
            SyncLock _undo
                _undo.Add(entry)
                If _undo.Count > MaxUndo Then _undo.RemoveRange(0, _undo.Count - MaxUndo)
                SaveUndo()
            End SyncLock
            Journal(If(holder = "", "unknown", holder), "write", id & ": " & String.Join("; ", notes.Take(12)) & If(notes.Count > 12, " ...", ""))
        End If
        Return New Dictionary(Of String, Object) From {{"ok", allOk}, {"results", results}, {"revert_with", id}}
    End Function

    ' {"op":"revert","request":"<id>"}  or  {"op":"revert","all":true}  (newest first)
    Private Function OpRevert(req As JsonNode, id As String, ls As Lease) As Dictionary(Of String, Object)
        Dim todo As New List(Of UndoEntry)
        SyncLock _undo
            If Flag(req, "all") Then
                todo.AddRange(Enumerable.Reverse(_undo))
            Else
                Dim rq = Str(req, "request")
                Dim e = _undo.LastOrDefault(Function(u) u.Id = rq)
                If e Is Nothing Then Throw New ArgumentException("nothing to revert for request '" & rq & "'")
                todo.Add(e)
            End If
        End SyncLock
        If todo.Count = 0 Then Return New Dictionary(Of String, Object) From {{"results", New List(Of Object)}, {"note", "nothing to revert"}}
        RequireLease(ls, "revert")
        CheckArmed()
        Dim results As New List(Of Object)
        Dim allOk = True
        For Each e In todo
            Dim failed = False
            For i = e.Records.Count - 1 To 0 Step -1
                Dim w = e.Records(i)
                Dim r As New Dictionary(Of String, Object) From {{"request", e.Id}, {"written_at", e.Time}, {"name", w.Name}}
                Try
                    Dim why = Blocked(w.Name)
                    If why IsNot Nothing Then Throw New InvalidOperationException("blocked: " & why)
                    Dim cur As Object = Nothing
                    Dim rb = _plc.Write(w.Name, w.Type, w.OldValue, cur)
                    r("restored") = rb
                    Audit(id, w.Name, w.Type, cur, w.OldValue.GetRawText(), rb, "revert " & e.Id)
                Catch ex As Exception
                    r("error") = ex.Message
                    allOk = False
                    failed = True
                End Try
                results.Add(r)
            Next
            ' Keep an entry that did not fully restore, so it can be retried.
            If Not failed Then
                SyncLock _undo
                    _undo.Remove(e)
                    SaveUndo()
                End SyncLock
            End If
        Next
        Journal(If(ls Is Nothing, "unknown", ls.Holder), "revert", id & ": reverted " & String.Join(", ", todo.Select(Function(e) e.Id)) & If(allOk, "", " (with errors)"))
        Return New Dictionary(Of String, Object) From {{"ok", allOk}, {"results", results}}
    End Function

    ' ---------------- offline project (L5X) ----------------
    Private Shared Function NeedStr(n As JsonNode, key As String) As String
        Dim v = Str(n, key)
        If String.IsNullOrWhiteSpace(v) Then Throw New ArgumentException("'" & key & "' missing")
        Return v
    End Function

    Private Function Rooted(p As String) As String
        Return If(Path.IsPathRooted(p), p, Path.Combine(_cfg.ExchangeDir, p))
    End Function

    ' The export is re-read when the file changes on disk.
    Private Function Index() As L5xIndex
        Dim f = _cfg.Project.L5x
        If String.IsNullOrWhiteSpace(f) AndAlso _cfg.Emulator IsNot Nothing Then f = _cfg.Emulator.L5x
        If String.IsNullOrWhiteSpace(f) Then Throw New InvalidOperationException("no export configured: set project.l5x in bridge.json to a controller L5X")
        f = Path.GetFullPath(Rooted(f))
        If _index Is Nothing OrElse Not _index.File.Equals(f, StringComparison.OrdinalIgnoreCase) OrElse File.GetLastWriteTime(f) <> _index.FileTime Then
            _index = New L5xIndex(f)
        End If
        Return _index
    End Function

    ' ---------------- Studio 5000 (Logix Designer SDK, offline operations) ----------------
    Private Function S5kRoots() As List(Of String)
        Dim roots = _cfg.Studio5000.Roots.Where(Function(r) Not String.IsNullOrWhiteSpace(r)).Select(Function(r) Path.GetFullPath(Rooted(r))).ToList()
        If roots.Count = 0 Then roots.Add(Path.GetFullPath(Path.Combine(_cfg.ExchangeDir, "..")))
        Return roots
    End Function

    Private Function S5kPath(req As JsonNode, key As String, required As Boolean) As String
        Dim v = Str(req, key)
        If String.IsNullOrWhiteSpace(v) Then
            If required Then Throw New ArgumentException("'" & key & "' missing")
            Return Nothing
        End If
        Return InRoots(v, key)
    End Function

    ' Full path, refused unless it is inside one of the folders the file tools may use.
    Private Function InRoots(v As String, key As String) As String
        Dim full = Path.GetFullPath(Rooted(v))
        Dim sep = Path.DirectorySeparatorChar
        If Not S5kRoots().Any(Function(r) full.StartsWith(r.TrimEnd(sep) & sep, StringComparison.OrdinalIgnoreCase)) Then
            Throw New UnauthorizedAccessException("'" & key & "' is outside the folders the file tools may use (" & String.Join("; ", S5kRoots()) & ")")
        End If
        Return full
    End Function

    ' ---------------- gate generator ----------------
    Private Function OpGateGenerate(req As JsonNode) As Dictionary(Of String, Object)
        Dim o As New GateOptions With {
            .L5x = InRoots(NeedStr(req, "l5x"), "l5x"), .OutFolder = InRoots(NeedStr(req, "out_folder"), "out_folder"),
            .Program = If(Str(req, "program"), ""), .RunTag = If(Str(req, "run_tag"), ""), .Shortcut = If(Str(req, "hmi_shortcut"), ""),
            .Gateway = If(Str(req, "gateway"), ""), .Overwrite = Flag(req, "overwrite")}
        If Str(req, "routine") IsNot Nothing Then o.Routine = Str(req, "routine")
        o.PermitS = CInt(Num(req, "permit_s", 120))
        o.ArmLimitMin = CInt(Num(req, "arm_limit_min", 30))
        Dim r = GateGen.Generate(o)
        Journal("gate", "gate", "gate draft generated for " & r("controller").ToString() & " in " & o.OutFolder)
        Return r
    End Function

    ' ---------------- FactoryTalk View ME files ----------------
    Private Function Hmi(req As JsonNode) As HmiFile
        Dim f = Str(req, "file")
        If String.IsNullOrWhiteSpace(f) Then f = _cfg.Hmi.File
        If String.IsNullOrWhiteSpace(f) Then Throw New InvalidOperationException("no HMI file: pass ""file"" (a .MER or an application folder) or set hmi.file in bridge.json")
        Dim full = InRoots(f, "file")
        Dim stamp = If(Directory.Exists(full), Directory.GetLastWriteTime(full), File.GetLastWriteTime(full))
        If _hmi Is Nothing OrElse Not _hmi.File.Equals(full, StringComparison.OrdinalIgnoreCase) OrElse stamp <> _hmiStamp Then
            _hmi = New HmiFile(full)
            _hmiStamp = stamp
        End If
        Return _hmi
    End Function

    Private Function TryIndex() As L5xIndex
        Try
            Return Index()
        Catch
            Return Nothing
        End Try
    End Function

    Private Function SchemaDirs(xmlFolder As String) As List(Of String)
        Dim l As New List(Of String)
        If Not String.IsNullOrWhiteSpace(_cfg.Hmi.SchemaDir) Then l.Add(Rooted(_cfg.Hmi.SchemaDir))
        If xmlFolder IsNot Nothing Then l.Add(xmlFolder)
        l.Add("C:\Program Files (x86)\Rockwell Software\RSView Enterprise\Schemas")
        Return l
    End Function

    Private Function OpHmiXmlCheck(req As JsonNode) As Dictionary(Of String, Object)
        Dim full = S5kPath(req, "file", True)
        If Not File.Exists(full) Then Throw New FileNotFoundException("display XML not found: " & full)
        Return HmiTools.XmlCheck(File.ReadAllText(full), full, SchemaDirs(Path.GetDirectoryName(full)), TryIndex())
    End Function

    ' Writes <folder>\<name>.xml (UTF-8) and BatchImport_<name>.xml (UTF-16), after checking the XML.
    Private Function OpHmiXmlSave(req As JsonNode) As Dictionary(Of String, Object)
        Dim name = NeedStr(req, "name")
        If Not System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_\- ]{1,60}$") Then Throw New ArgumentException("'name' may only use letters, digits, space, _ and - (it becomes the display name)")
        Dim folder = S5kPath(req, "folder", True)
        Dim xml = NeedStr(req, "xml")
        Dim target = Path.Combine(folder, name & ".xml")
        Dim batch = Path.Combine(folder, "BatchImport_" & name & ".xml")
        If File.Exists(target) AndAlso Not Flag(req, "overwrite") Then Throw New IOException("already exists (pass overwrite): " & target)
        Dim check = HmiTools.XmlCheck(xml, target, SchemaDirs(folder), TryIndex())
        Dim resp As New Dictionary(Of String, Object) From {{"check", check}}
        If Not CBool(check("ok")) AndAlso Not (Flag(req, "force") AndAlso CBool(check("well_formed"))) Then
            resp("ok") = False
            resp("saved") = False
            resp("error") = "not saved: the check found problems (fix them, or pass force to save anyway; XML that is not well-formed is never saved)"
            Return resp
        End If
        Directory.CreateDirectory(folder)
        File.WriteAllText(target, xml, New System.Text.UTF8Encoding(False))
        File.WriteAllText(batch, "<gfxImport>" & vbCrLf & "    <import importFile=""" & name & ".xml""/>" & vbCrLf & "</gfxImport>" & vbCrLf, System.Text.Encoding.Unicode)
        Journal("hmi", "hmi", "display XML saved: " & target)
        resp("saved") = True
        resp("display_xml") = target
        resp("batch_import_file") = batch
        resp("how_to_import") = "In View Studio: right-click Displays > Import and Export > import, 'Multiple displays batch import file', pick the batch file. A new display is created with this name. Re-importing over an existing display only ADDS objects with new names; existing objects are skipped, not updated."
        Return resp
    End Function

    Private Function S5kHelper() As String
        Dim h = _cfg.Studio5000.Helper
        If Not String.IsNullOrWhiteSpace(h) Then
            h = Rooted(h)
            If File.Exists(h) Then Return h
            Throw New FileNotFoundException("studio5000.helper not found: " & h)
        End If
        Dim exeName = "PlcBridge.S5k" & If(OperatingSystem.IsWindows(), ".exe", "")
        ' published folder (publish.cmd): the helper sits beside this program
        Dim beside = Path.Combine(AppContext.BaseDirectory, exeName)
        If File.Exists(beside) Then Return beside
        Dim dir = New DirectoryInfo(AppContext.BaseDirectory)
        For up = 1 To 5   ' ...\PlcBridge\bin\Release\net8.0  ->  ...\PlcBridge.S5k\bin\*\*
            If dir Is Nothing Then Exit For
            Dim cand = Path.Combine(dir.FullName, "PlcBridge.S5k", "bin")
            If Directory.Exists(cand) Then
                Dim found = Directory.GetFiles(cand, exeName, SearchOption.AllDirectories).OrderByDescending(Function(f) File.GetLastWriteTime(f)).FirstOrDefault()
                If found IsNot Nothing Then Return found
            End If
            dir = dir.Parent
        Next
        Throw New FileNotFoundException("PlcBridge.S5k.exe was not found beside PlcBridge or in the repo build folders. Build it with build-bridge.cmd or publish.cmd (needs the Logix Designer SDK installed).")
    End Function

    Private Function OpS5k(op As String, req As JsonNode, id As String) As Dictionary(Of String, Object)
        Dim hop = op.Substring(4)
        Dim hreq As New JsonObject()
        Select Case hop
            Case "info"
            Case "export"
                hreq("acd") = S5kPath(req, "acd", True)
                hreq("out") = S5kPath(req, "out", True)
                If Not hreq("out").ToString().EndsWith(".L5X", StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("'out' must end in .L5X")
                hreq("overwrite") = If(Flag(req, "overwrite"), "true", "false")
            Case "partial_export"
                hreq("acd") = S5kPath(req, "acd", True)
                hreq("out") = S5kPath(req, "out", True)
                hreq("xpath") = NeedStr(req, "xpath")
                hreq("overwrite") = If(Flag(req, "overwrite"), "true", "false")
            Case "partial_import"
                hreq("acd") = S5kPath(req, "acd", True)
                hreq("file") = S5kPath(req, "file", True)
                hreq("save_as") = S5kPath(req, "save_as", True)
                hreq("xpath") = NeedStr(req, "xpath")
                If Not hreq("save_as").ToString().EndsWith(".ACD", StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("'save_as' must end in .ACD")
                If Str(req, "collision") IsNot Nothing Then hreq("collision") = Str(req, "collision")
            Case "online_status"
                hreq("acd") = S5kPath(req, "acd", True)
                If Str(req, "comm_path") IsNot Nothing Then hreq("comm_path") = Str(req, "comm_path")
                If req("go_online") IsNot Nothing Then hreq("go_online") = If(Flag(req, "go_online"), "true", "false")
            Case "upload"
                hreq("comm_path") = NeedStr(req, "comm_path")
                hreq("save_as") = S5kPath(req, "save_as", True)
                If Not hreq("save_as").ToString().EndsWith(".ACD", StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("'save_as' must end in .ACD")
                If File.Exists(hreq("save_as").ToString()) Then Throw New IOException("save_as already exists: " & hreq("save_as").ToString())
            Case "download"
                hreq("acd") = S5kPath(req, "acd", True)
                If Str(req, "comm_path") IsNot Nothing Then hreq("comm_path") = Str(req, "comm_path")
                hreq("stop_controller") = If(Flag(req, "stop_controller"), "true", "false")
            Case "set_mode"
                hreq("acd") = S5kPath(req, "acd", True)
                If Str(req, "comm_path") IsNot Nothing Then hreq("comm_path") = Str(req, "comm_path")
                Dim want = NeedStr(req, "mode")
                Dim canon = {"Run", "Program", "Test"}.FirstOrDefault(Function(m) m.Equals(want, StringComparison.OrdinalIgnoreCase))
                If canon Is Nothing Then Throw New ArgumentException("'mode' must be Run, Program or Test")
                hreq("mode") = canon
            Case Else
                Throw New ArgumentException("unknown op '" & op & "' (s5k_info|s5k_export|s5k_partial_export|s5k_partial_import|s5k_online_status|s5k_upload|s5k_download|s5k_set_mode)")
        End Select
        Dim isOnline = (hop = "online_status" OrElse hop = "upload" OrElse hop = "download" OrElse hop = "set_mode")
        Dim needsApproval = (hop = "download" OrElse hop = "set_mode")
        If isOnline AndAlso Not _cfg.Studio5000.AllowOnline Then
            Throw New InvalidOperationException("the Studio 5000 online tools are switched off on this bridge (studio5000.allowOnline in bridge.json)")
        End If
        Dim approval As Approval.Outcome = Nothing
        Dim permit As String = Nothing, permitText As String = Nothing
        ' The Studio 5000 preflight takes about a minute. Look at the permit now as well, so a button pressed just before
        ' the request still counts when the preflight is done. Which controller it belongs to is checked after the preflight.
        Dim permitAtStart = False
        If needsApproval AndAlso _emu Is Nothing AndAlso Not String.IsNullOrWhiteSpace(_cfg.Studio5000.PermitTag) Then
            Try
                permitAtStart = _plc.ReadBool(_cfg.Studio5000.PermitTag)
            Catch
            End Try
        End If
        Dim helper = S5kHelper()
        Dim work = Path.Combine(_stateDir, "s5k")
        Directory.CreateDirectory(work)
        Dim reqFile = Path.Combine(work, id & "_req.json"), outFile = Path.Combine(work, id & "_out.json")
        Dim result As JsonNode
        Dim console As String = ""
        SyncLock _s5kLock   ' one Studio 5000 job at a time
            File.WriteAllText(reqFile, hreq.ToJsonString())
            Dim psi As New System.Diagnostics.ProcessStartInfo(helper) With {
                .UseShellExecute = False, .CreateNoWindow = True, .RedirectStandardOutput = True, .RedirectStandardError = True,
                .RedirectStandardInput = True, .WorkingDirectory = work}
            psi.ArgumentList.Add(hop)
            psi.ArgumentList.Add(reqFile)
            psi.ArgumentList.Add(outFile)
            Log(id & " s5k " & hop & " started")
            Using pr = System.Diagnostics.Process.Start(psi)
                Dim so = pr.StandardOutput.ReadToEndAsync()
                Dim se = pr.StandardError.ReadToEndAsync()
                If needsApproval Then
                    ' The helper stops after its preflight and waits. Only the line GO lets it continue.
                    Dim pfFile = outFile & ".preflight"
                    Dim waitUntil = DateTime.UtcNow.AddSeconds(Math.Max(30, _cfg.Studio5000.TimeoutS))
                    While Not pr.HasExited AndAlso Not File.Exists(pfFile) AndAlso DateTime.UtcNow < waitUntil
                        Thread.Sleep(150)
                    End While
                    Dim answer = "NO preflight did not finish"
                    If File.Exists(pfFile) AndAlso Not pr.HasExited Then
                        Try
                            Dim pf = JsonNode.Parse(File.ReadAllText(pfFile))
                            Dim permitNote As String = Nothing
                            permit = MachinePermit(Str(pf, "comm_path"), permitAtStart, permitNote)
                            permitText = permitNote
                            If permit = "missing" OrElse permit = "error" Then
                                ' Nobody at the machine has said yes: do not even ask at the PC.
                                approval = New Approval.Outcome With {.Approved = False, .Method = "none", .Detail = permitNote}
                                Journal("s5k", "s5k", id & " " & hop & " @ " & Str(pf, "comm_path") & " refused before asking: " & permitNote)
                            Else
                                approval = AskApproval(hop, pf, id, permit, permitNote)
                            End If
                            answer = If(approval.Approved, "GO", "NO " & approval.Detail)
                        Catch ex As Exception
                            answer = "NO " & ex.Message
                        End Try
                    End If
                    Try
                        pr.StandardInput.WriteLine(answer)
                        pr.StandardInput.Close()
                    Catch
                    End Try
                Else
                    Try
                        pr.StandardInput.Close()
                    Catch
                    End Try
                End If
                If Not pr.WaitForExit(Math.Max(30, _cfg.Studio5000.TimeoutS) * 1000) Then
                    Try
                        pr.Kill(True)
                    Catch
                    End Try
                    Throw New TimeoutException("Studio 5000 helper did not finish in " & _cfg.Studio5000.TimeoutS.ToString() & " s and was stopped. Check for a Logix Designer dialog waiting on the desktop.")
                End If
                console = (so.Result & se.Result).Trim()
            End Using
            If Not File.Exists(outFile) Then Throw New IOException("Studio 5000 helper wrote no result. Output: " & If(console.Length > 600, console.Substring(console.Length - 600), console))
            result = JsonNode.Parse(File.ReadAllText(outFile))
        End SyncLock
        Dim ok = Flag(result, "ok")
        If hop <> "info" Then
            Dim what = If(hreq("acd") IsNot Nothing, Path.GetFileName(hreq("acd").ToString()), If(hreq("save_as") IsNot Nothing, Path.GetFileName(hreq("save_as").ToString()), ""))
            Journal("s5k", "s5k", id & " " & hop & " " & what & If(Str(result, "comm_path") IsNot Nothing, " @ " & Str(result, "comm_path"), "") &
                    If(hop = "set_mode", " -> " & hreq("mode").ToString(), "") & If(ok, " ok", " FAILED: " & Str(result, "error")))
        End If
        Dim resp As New Dictionary(Of String, Object) From {{"ok", ok}, {"result", result}}
        If approval IsNot Nothing Then
            resp("approval") = New Dictionary(Of String, Object) From {{"approved", approval.Approved}, {"method", approval.Method}, {"detail", approval.Detail}}
            resp("machine_permit") = New Dictionary(Of String, Object) From {{"state", permit}, {"detail", permitText}}
        ElseIf needsApproval Then
            resp("approval") = New Dictionary(Of String, Object) From {{"approved", False}, {"method", "none"}, {"detail", "not asked: the request stopped before the approval step"}}
        End If
        If Not ok Then resp("error") = Str(result, "error")
        If console <> "" Then resp("console_tail") = If(console.Length > 800, console.Substring(console.Length - 800), console)
        Return resp
    End Function

    ' What the person at the PC is shown, built from what the helper actually read from the controller.
    ' Has a person AT THE MACHINE allowed this? They press a button on the HMI; the controller holds the permit bit for a
    ' short time and clears it itself. Read over the bridge's own tag connection, never written by the bridge.
    '   given       the bit is set
    '   missing     the controller has the bit and it is not set            -> refused, nobody is asked
    '   error       the bit could not be read                               -> refused, nobody is asked
    '   unavailable this controller cannot be asked (no such tag, or the bridge's tag connection is another controller
    '               or the emulator)                                         -> the dialog alone decides, and says so
    Private Function MachinePermit(comm As String, setAtStart As Boolean, ByRef note As String) As String
        Dim tag = _cfg.Studio5000.PermitTag
        If String.IsNullOrWhiteSpace(tag) Then
            note = "no permit tag is configured (studio5000.permitTag)"
            Return "unavailable"
        End If
        If _emu IsNot Nothing Then
            note = "this bridge's tag connection is the emulator, not the controller"
            Return "unavailable"
        End If
        Dim target = If(comm, "").Split("\"c, "/"c).LastOrDefault()
        If target Is Nothing OrElse Not target.Trim().Equals(_cfg.Plc.Gateway.Trim(), StringComparison.OrdinalIgnoreCase) Then
            note = "this bridge's tag connection (" & _cfg.Plc.Gateway & ") is not the target controller"
            Return "unavailable"
        End If
        If setAtStart Then
            note = tag & " was set when the request arrived: a person at the machine pressed the permit button"
            Return "given"
        End If
        Try
            If _plc.ReadBool(tag) Then
                note = tag & " is set: a person at the machine pressed the permit button"
                Return "given"
            End If
            note = "no permit from the machine: someone must press the permit button on the HMI at the machine, then ask again (the permit clears itself after a short time)"
            Return "missing"
        Catch ex As Exception
            Dim m = ex.Message & If(ex.InnerException IsNot Nothing, " " & ex.InnerException.Message, "")
            If m.IndexOf("NotFound", StringComparison.OrdinalIgnoreCase) >= 0 Then
                note = "the controller has no " & tag & " tag (no permit rung in it)"
                Return "unavailable"
            End If
            note = "the machine permit (" & tag & ") could not be read: " & ex.Message
            Return "error"
        End Try
    End Function

    Private Function AskApproval(hop As String, pf As JsonNode, id As String, permit As String, permitNote As String) As Approval.Outcome
        Dim comm = Str(pf, "comm_path")
        Dim target = If(comm, "").Split("\"c, "/"c).LastOrDefault()
        If target IsNot Nothing Then target = target.Trim()
        Dim modeNow = Str(pf, "controller_mode")
        Dim sb As New System.Text.StringBuilder()
        If hop = "download" Then
            Dim prj = pf("project")
            sb.AppendLine("PlcBridge was asked to DOWNLOAD a project to a controller.")
            sb.AppendLine()
            sb.AppendLine("Target:    " & comm)
            sb.AppendLine("Project:   " & Path.GetFileName(Str(prj, "path")))
            sb.AppendLine("           saved " & Str(prj, "modified"))
            sb.AppendLine("Mode now:  " & modeNow)
            If Flag(pf, "will_stop_controller") Then sb.AppendLine("           THE CONTROLLER WILL BE PUT IN PROGRAM MODE (machine stops).")
            sb.AppendLine("After:     the program in the controller is replaced; it is not returned to Run.")
        Else
            sb.AppendLine("PlcBridge was asked to CHANGE CONTROLLER MODE.")
            sb.AppendLine()
            sb.AppendLine("Target:    " & comm)
            sb.AppendLine("Mode now:  " & modeNow)
            sb.AppendLine("Requested: " & Str(pf, "requested_mode").ToUpperInvariant())
        End If
        If permit = "given" Then
            sb.AppendLine("Permit:    given at the machine HMI.")
        Else
            sb.AppendLine("Permit:    NONE FROM THE MACHINE. Nobody at the machine has confirmed.")
            sb.AppendLine("           (" & permitNote & ")")
        End If
        sb.AppendLine()
        sb.Append("Request " & id & ", " & DateTime.Now.ToString("HH:mm:ss"))
        Log(id & " s5k " & hop & " waiting for approval at the PC (" & comm & ")")
        Dim o = Approval.Ask("PlcBridge: approve " & If(hop = "download", "download", "mode change") & "?", sb.ToString(), target, _cfg.Studio5000.ApprovalTimeoutS)
        Journal("s5k", "s5k", id & " " & hop & " @ " & comm & " machine permit: " & permit & "; approval: " & If(o.Approved, "APPROVED", "NOT approved") & " (" & o.Method & ", " & o.Detail & ")")
        Return o
    End Function

    ' ---------------- emulator-only ops ----------------
    ' sim_status : what the emulator loaded and what it could not emulate
    ' sim_set    : {"sets":[{"name":..,"value":..}]}  force any tag (inputs included); no lease, no arming, no blocklist
    ' sim_module : {"name":"DR805_ESC_PF525","online":false}  what GSV EntryStatus reports for a module
    Private Function OpSim(op As String, req As JsonNode) As Dictionary(Of String, Object)
        If _emu Is Nothing Then Throw New InvalidOperationException(op & " only works when the bridge target is the emulator (emulator.enabled in bridge.json)")
        If op = "sim_status" Then Return _emu.Stats()
        If op = "sim_module" Then
            Dim nm = Str(req, "name")
            If String.IsNullOrWhiteSpace(nm) Then Throw New ArgumentException("'name' missing")
            Dim online = req("online") Is Nothing OrElse Flag(req, "online")
            _emu.SetModuleOnline(nm, online)
            Return New Dictionary(Of String, Object) From {{"module", nm}, {"online", online}}
        End If
        Dim arr = req("sets")
        If arr Is Nothing OrElse Not TypeOf arr Is JsonArray Then Throw New ArgumentException("'sets' missing: [{""name"":..,""value"":..}]")
        Dim results As New List(Of Object)
        Dim allOk = True
        Dim notes As New List(Of String)
        For Each w In arr.AsArray()
            Dim nm = Str(w, "name")
            Dim r As New Dictionary(Of String, Object) From {{"name", nm}}
            Try
                Dim oldV As Object = Nothing
                r("new") = _emu.Write(nm, Nothing, ToElement(w("value")), oldV)
                r("old") = oldV
                notes.Add(nm & "=" & JsonSerializer.Serialize(r("new"), _json))
            Catch ex As Exception
                r("error") = ex.Message
                allOk = False
            End Try
            results.Add(r)
        Next
        If notes.Count > 0 Then Journal("sim", "sim", "sim_set " & String.Join("; ", notes.Take(12)) & If(notes.Count > 12, " ...", ""))
        Return New Dictionary(Of String, Object) From {{"ok", allOk}, {"results", results}}
    End Function

    ' ---------------- watch ----------------
    ' {"op":"watch","tags":[..],"interval_ms":100,"duration_s":10} -> out\<id>.csv ; poll with watch_get
    Private Function OpWatch(req As JsonNode, id As String, ls As Lease) As Dictionary(Of String, Object)
        Dim specs = ParseSpecs(req("tags"))
        Dim interval = Math.Max(20, CInt(Num(req, "interval_ms", 100)))
        Dim dur = Math.Min(Math.Max(Num(req, "duration_s", 10.0), 0.1), 600)
        For Each s In specs
            s.Type = _plc.ResolveType(s.Name, s.Type)
        Next
        Dim csv = Path.Combine(_outDir, id & ".csv")
        Dim st As New WatchState With {
            .Id = id, .Csv = csv, .Tags = specs.Select(Function(s) s.Name).ToList(),
            .IntervalMs = interval, .DurationS = dur, .Started = DateTime.Now
        }
        SyncLock _watchStates
            _watchStates(id) = st
        End SyncLock
        Interlocked.Increment(_watches)
        Dim leaseId = If(ls Is Nothing, Nothing, ls.Id)
        Dim worker As New Thread(Sub() WatchWorker(st, specs, leaseId)) With {.IsBackground = True}
        worker.Start()
        Return New Dictionary(Of String, Object) From {{"started", True}, {"watch", id}, {"csv", csv}, {"done_file", id & "_done.json"}, {"interval_ms", interval}, {"duration_s", dur}}
    End Function

    Private Sub WatchWorker(st As WatchState, specs As List(Of TagSpec), leaseId As String)
        Try
            Using fs As New FileStream(st.Csv, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                  sw As New StreamWriter(fs)
                sw.AutoFlush = True
                sw.WriteLine("t_ms," & String.Join(",", specs.Select(Function(s) Q(s.Name))))
                Dim clock = System.Diagnostics.Stopwatch.StartNew()
                Dim lastRenew = 0L
                While _running AndAlso clock.Elapsed.TotalSeconds < st.DurationS
                    Dim t0 = clock.ElapsedMilliseconds
                    ' A watch started under a lease is work done for that holder: keep the lease alive while it runs.
                    If leaseId IsNot Nothing AndAlso t0 - lastRenew >= 1000 Then
                        lastRenew = t0
                        Try
                            TouchLease(leaseId)
                        Catch
                            leaseId = Nothing
                        End Try
                    End If
                    Dim cells As New List(Of String) From {t0.ToString()}
                    For Each s In specs
                        Try
                            Dim v = _plc.Read(s.Name, s.Type, s.Count)
                            cells.Add(Q(JsonSerializer.Serialize(v, _json).Trim(""""c)))
                        Catch ex As Exception
                            cells.Add("ERR")
                            st.ReadErrors += 1
                            st.LastError = ex.Message
                        End Try
                    Next
                    sw.WriteLine(String.Join(",", cells))
                    st.Samples += 1
                    Dim wait = st.IntervalMs - CInt(clock.ElapsedMilliseconds - t0)
                    If wait > 0 Then Thread.Sleep(wait)
                End While
            End Using
            st.Done = True
            WriteOut(st.Id & "_done", New Dictionary(Of String, Object) From {{"ok", st.ReadErrors = 0}, {"id", st.Id}, {"samples", st.Samples}, {"read_errors", st.ReadErrors}, {"last_error", st.LastError}, {"csv", st.Csv}})
        Catch ex As Exception
            st.Failed = ex.Message
            st.Done = True
            WriteOut(st.Id & "_done", New Dictionary(Of String, Object) From {{"ok", False}, {"id", st.Id}, {"error", ex.Message}})
        Finally
            Interlocked.Decrement(_watches)
        End Try
    End Sub

    ' {"op":"watch_get","watch":"<id>","rows":20}  rows = last N CSV rows returned inline (0 = none, max 2000)
    Private Function OpWatchGet(req As JsonNode) As Dictionary(Of String, Object)
        Dim wid = If(Str(req, "watch"), Str(req, "request"))
        If String.IsNullOrWhiteSpace(wid) Then Throw New ArgumentException("'watch' missing (the id returned by watch)")
        Dim st As WatchState = Nothing
        SyncLock _watchStates
            _watchStates.TryGetValue(wid, st)
        End SyncLock
        If st Is Nothing Then Throw New ArgumentException("unknown watch '" & wid & "' (watch state is lost when the bridge restarts; the CSV may still be in out\)")
        Dim resp As New Dictionary(Of String, Object) From {
            {"watch", st.Id}, {"done", st.Done}, {"samples", st.Samples}, {"read_errors", st.ReadErrors},
            {"last_error", st.LastError}, {"tags", st.Tags}, {"interval_ms", st.IntervalMs}, {"duration_s", st.DurationS},
            {"elapsed_s", Math.Round((DateTime.Now - st.Started).TotalSeconds, 1)}, {"csv", st.Csv}
        }
        If st.Failed <> "" Then
            resp("ok") = False
            resp("error") = st.Failed
        End If
        Dim rows = Math.Min(CInt(Num(req, "rows", 0)), 2000)
        If rows > 0 AndAlso File.Exists(st.Csv) Then
            Dim lines As New List(Of String)
            Using fs As New FileStream(st.Csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite),
                  sr As New StreamReader(fs)
                While Not sr.EndOfStream
                    lines.Add(sr.ReadLine())
                End While
            End Using
            If lines.Count > 0 Then
                resp("header") = lines(0)
                resp("rows") = lines.Skip(Math.Max(1, lines.Count - rows)).ToList()
            End If
        End If
        Return resp
    End Function

    ' ---------------- journal ----------------
    ' One JSON object per line in state\journal.jsonl. The next agent reads this to pick up where the last one stopped.
    Public Sub Journal(who As String, kind As String, text As String)
        Try
            Dim o As New JsonObject From {
                {"t", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")}, {"who", who}, {"kind", kind}, {"text", text}
            }
            SyncLock _logLock
                File.AppendAllText(_journalFile, o.ToJsonString() & Environment.NewLine)
            End SyncLock
        Catch
        End Try
    End Sub

    Private Function OpJournalAdd(req As JsonNode, source As String, ls As Lease) As Dictionary(Of String, Object)
        Dim text = Str(req, "text")
        If String.IsNullOrWhiteSpace(text) Then Throw New ArgumentException("'text' missing")
        Dim who = Str(req, "author")
        If String.IsNullOrWhiteSpace(who) Then who = If(ls IsNot Nothing, ls.Holder, source)
        Dim kind = Str(req, "kind")
        If String.IsNullOrWhiteSpace(kind) Then kind = "note"
        Journal(who, kind, text)
        Return New Dictionary(Of String, Object) From {{"added", True}}
    End Function

    ' {"op":"journal_read","n":20,"kind":"note"}  newest last
    Private Function OpJournalRead(req As JsonNode) As Dictionary(Of String, Object)
        Dim n = Math.Min(Math.Max(CInt(Num(req, "n", 20)), 1), 500)
        Dim kind = Str(req, "kind")
        Dim entries As New List(Of Object)
        Dim total = 0
        If File.Exists(_journalFile) Then
            Dim lines As String()
            SyncLock _logLock
                lines = File.ReadAllLines(_journalFile)
            End SyncLock
            For Each ln In lines
                If String.IsNullOrWhiteSpace(ln) Then Continue For
                Try
                    Dim o = JsonNode.Parse(ln)
                    If Not String.IsNullOrEmpty(kind) AndAlso Not kind.Equals(Str(o, "kind"), StringComparison.OrdinalIgnoreCase) Then Continue For
                    entries.Add(o)
                Catch
                End Try
            Next
            total = entries.Count
            If entries.Count > n Then entries = entries.Skip(entries.Count - n).ToList()
        End If
        Return New Dictionary(Of String, Object) From {{"total", total}, {"entries", entries}}
    End Function

    ' ---------------- undo persistence ----------------
    Private Sub LoadUndo()
        If Not File.Exists(_undoFile) Then Return
        Try
            Dim st = JsonSerializer.Deserialize(Of UndoState)(File.ReadAllText(_undoFile), _json)
            If st IsNot Nothing AndAlso st.Entries IsNot Nothing Then _undo.AddRange(st.Entries.Where(Function(e) e IsNot Nothing AndAlso e.Records IsNot Nothing))
        Catch ex As Exception
            ' Do not lose the file: set it aside and carry on with an empty undo list.
            Dim bad = _undoFile & ".bad_" & DateTime.Now.ToString("yyyyMMdd_HHmmss")
            Try
                File.Move(_undoFile, bad)
            Catch
            End Try
            Log("undo.json unreadable (" & ex.Message & ") - moved to " & bad)
        End Try
    End Sub

    ' Caller holds SyncLock _undo.
    Private Sub SaveUndo()
        Try
            Dim tmp = _undoFile & ".tmp"
            File.WriteAllText(tmp, JsonSerializer.Serialize(New UndoState With {.Entries = _undo}, _json))
            File.Move(tmp, _undoFile, True)
        Catch ex As Exception
            Log("undo save failed: " & ex.Message)
            _lastError = "undo save failed: " & ex.Message
        End Try
    End Sub

    ' ---------------- heartbeat + status ----------------
    Private Sub HeartbeatLoop()
        Dim warned = False
        Dim lastStatus = DateTime.MinValue
        While _running
            Try
                ' Beat only while someone holds a lease. No lease -> the PLC's stale timer disarms it.
                Dim beat = (Not _cfg.RequireLease) OrElse (ActiveLease() IsNot Nothing)
                If beat Then
                    _hb = (_hb + 1) Mod 1000000
                    _plc.WriteDint(_cfg.HeartbeatTag, _hb)
                End If
                _beating = beat
                _armed = _plc.ReadBool(_cfg.ArmTag)
                _hbOk = True
                If warned Then Log("PLC comms restored")
                warned = False
            Catch ex As Exception
                _hbOk = False
                _beating = False
                _armed = Nothing
                _lastError = "heartbeat: " & ex.Message
                If Not warned Then
                    Log(_lastError)
                    warned = True
                End If
                Thread.Sleep(2000)
            End Try
            If (DateTime.Now - lastStatus).TotalSeconds >= 2 Then
                WriteStatus("running")
                lastStatus = DateTime.Now
            End If
            Thread.Sleep(Math.Max(100, _cfg.HeartbeatMs))
        End While
    End Sub

    Private Sub WriteStatus(state As String)
        Try
            Dim st = OpStatus()
            st("state") = state
            st("time") = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            WriteOut("status", st)
        Catch
        End Try
    End Sub

    ' ---------------- files / logs ----------------
    Public Function ToJson(obj As Object) As String
        Return JsonSerializer.Serialize(obj, _json)
    End Function

    Private Sub WriteOut(name As String, obj As Object)
        Dim final = Path.Combine(_outDir, name & ".json")
        Dim tmp = final & ".tmp"
        File.WriteAllText(tmp, JsonSerializer.Serialize(obj, _json))
        File.Move(tmp, final, True)
    End Sub

    Private Shared Function Q(s As String) As String
        If s Is Nothing Then Return ""
        Return """" & s.Replace("""", """""") & """"
    End Function

    Private Sub Audit(req As String, tag As String, type As String, oldV As Object, requested As String, readback As Object, result As String)
        SyncLock _logLock
            Dim f = Path.Combine(_logDir, "writes_" & DateTime.Now.ToString("yyyyMMdd") & ".csv")
            Dim isNew = Not File.Exists(f)
            Using sw As New StreamWriter(f, True)
                If isNew Then sw.WriteLine("time,request,tag,type,old,requested,readback,result")
                sw.WriteLine(String.Join(",", {
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), Q(req), Q(tag), Q(type),
                    Q(If(oldV Is Nothing, "", JsonSerializer.Serialize(oldV, _json))), Q(requested),
                    Q(If(readback Is Nothing, "", JsonSerializer.Serialize(readback, _json))), Q(result)}))
            End Using
        End SyncLock
    End Sub

    Public Sub Log(msg As String)
        Dim line = DateTime.Now.ToString("HH:mm:ss.fff") & "  " & msg
        Console.WriteLine(line)
        Try
            RaiseEvent Logged(line)
        Catch
        End Try
        SyncLock _logLock
            Try
                File.AppendAllText(Path.Combine(_logDir, "bridge_" & DateTime.Now.ToString("yyyyMMdd") & ".log"), line & Environment.NewLine)
            Catch
            End Try
        End SyncLock
    End Sub

    Private Sub Prune()
        For Each f In Directory.GetFiles(_outDir, "*.json")
            If Path.GetFileName(f).Equals("status.json", StringComparison.OrdinalIgnoreCase) Then Continue For
            If (DateTime.Now - File.GetLastWriteTime(f)).TotalHours >= 1 Then
                Try
                    File.Delete(f)
                Catch
                End Try
            End If
        Next
        For Each f In Directory.GetFiles(_outDir, "*.csv")
            If (DateTime.Now - File.GetLastWriteTime(f)).TotalDays >= 7 Then
                Try
                    File.Delete(f)
                Catch
                End Try
            End If
        Next
        If _seen.Count > 5000 Then _seen.Clear()
        SyncLock _watchStates
            For Each k In _watchStates.Where(Function(kv) kv.Value.Done AndAlso (DateTime.Now - kv.Value.Started).TotalHours >= 24).Select(Function(kv) kv.Key).ToList()
                _watchStates.Remove(k)
            Next
        End SyncLock
    End Sub
End Class
