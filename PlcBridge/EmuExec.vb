Option Strict Off
Option Infer On

Imports System.Linq
Imports System.Text
Imports System.Xml.Linq

' ---------------------------------------------------------------------------------------------
' PLC emulator, part 2: the controller model. Loads an L5X, then scans its tasks:
' ladder (RLL), structured text (ST), add-on instructions, timers, counters, and simple
' stand-in models for PowerFlex 525 drives and one motion axis.
' ---------------------------------------------------------------------------------------------

' One ladder element: an instruction, or a branch of parallel legs.
Public Class RElem
    Public Name As String
    Public Args As String()
    Public X As Expr()               ' compiled argument expressions (lazy)
    Public P As CPath()              ' compiled argument tag paths (lazy)
    Public Legs As List(Of List(Of RElem))
End Class

Public Class AxState
    Public Axis As Node
    Public JogVel As Double
    Public Moving As Boolean
    Public Target As Double
    Public Speed As Double
    Public MoveCtrl As Node
End Class

Public Class Emu
    Public ReadOnly L As New Object()
    Public Name As String = ""
    Public Processor As String = ""
    Public ReadOnly Tags As New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Aliases As New Dictionary(Of String, CPath)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Programs As New Dictionary(Of String, EmuProgram)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Tasks As New List(Of EmuTask)
    Public ReadOnly TypeDefs As New Dictionary(Of String, TypeDef)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Modules As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly ModuleOffline As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Unsupported As New Dictionary(Of String, Integer)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Errors As New Dictionary(Of String, String)
    Public ReadOnly LoadWarnings As New List(Of String)
    Public ReadOnly Undefined As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Public ScanCount As Long
    Public LastScanMs As Double
    Public NowMs As Long
    Public DriveModels As Boolean = True

    Private ReadOnly _clock As System.Diagnostics.Stopwatch = System.Diagnostics.Stopwatch.StartNew()
    Private ReadOnly _axes As New Dictionary(Of Node, AxState)
    Private ReadOnly _drives As New List(Of Node())
    Private _lastMs As Long
    Private _firstScan As Node
    Private _rungCount As Integer
    Private _stCount As Integer

    ' ================================== loading ==============================================
    Private Sub BuiltIn(name As String, ParamArray members As String())
        Dim td As New TypeDef With {.Name = name}
        For Each m In members
            Dim p = m.Split(":"c)
            td.Members.Add(New MemberDef With {.Name = p(0), .Type = If(p.Length > 1, p(1), "BOOL"), .Dims = If(p.Length > 2, New Integer() {Integer.Parse(p(2))}, Nothing)})
        Next
        TypeDefs(name) = td
    End Sub

    Public Sub Load(file As String)
        BuiltIn("TIMER", "PRE:DINT", "ACC:DINT", "EN", "TT", "DN")
        BuiltIn("COUNTER", "PRE:DINT", "ACC:DINT", "CU", "CD", "DN", "OV", "UN")
        BuiltIn("CONTROL", "LEN:DINT", "POS:DINT", "EN", "EU", "DN", "EM", "ER", "UL", "IN", "FD")
        BuiltIn("FBD_TIMER", "EnableIn", "TimerEnable", "PRE:DINT", "Reset", "EnableOut", "ACC:DINT", "EN", "TT", "DN", "Status:DINT", "InstructFault", "PresetInv")
        BuiltIn("MESSAGE", "Flags:INT", "EW", "ER", "DN", "ST", "EN", "TO", "EN_CC", "ERR:INT", "EXERR:DINT", "REQ_LEN:INT", "DN_LEN:INT")
        BuiltIn("MOTION_INSTRUCTION", "FLAGS:DINT", "EN", "DN", "ER", "PC", "IP", "AC", "ACCEL", "DECEL", "ERR:INT", "STATUS:SINT", "STATE:SINT", "SEGMENT:DINT", "EXERR:SINT")
        BuiltIn("STRING", "LEN:DINT", "DATA:SINT:82")
        TypeDefs("MESSAGE").Open = True
        TypeDefs("MOTION_INSTRUCTION").Open = True
        TypeDefs("FBD_TIMER").Open = True

        Dim doc = XDocument.Load(file)
        Dim c = doc.Root.Element("Controller")
        If c Is Nothing Then Throw New InvalidOperationException("not a controller L5X export (no <Controller>): " & file)
        Name = CStr(c.Attribute("Name"))
        Processor = CStr(c.Attribute("ProcessorType")) & " v" & CStr(c.Attribute("MajorRev")) & "." & CStr(c.Attribute("MinorRev"))

        For Each dt In c.Elements("DataTypes").Elements("DataType")
            Dim td As New TypeDef With {.Name = CStr(dt.Attribute("Name"))}
            For Each m In dt.Elements("Members").Elements("Member")
                If CStr(m.Attribute("Hidden")) = "true" Then Continue For
                Dim t = CStr(m.Attribute("DataType")).ToUpperInvariant()
                If t = "BIT" Then t = "BOOL"
                td.Members.Add(New MemberDef With {.Name = CStr(m.Attribute("Name")), .Type = t, .Dims = ParseDims(CStr(m.Attribute("Dimension")))})
            Next
            TypeDefs(td.Name) = td
        Next

        For Each a In c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition")
            Dim td As New TypeDef With {.Name = CStr(a.Attribute("Name")), .IsAoi = True}
            For Each p In a.Elements("Parameters").Elements("Parameter")
                Dim usage = CStr(p.Attribute("Usage"))
                Dim t = CStr(p.Attribute("DataType")).ToUpperInvariant()
                If t = "BIT" Then t = "BOOL"
                Dim pn = CStr(p.Attribute("Name"))
                If usage <> "InOut" Then td.Members.Add(New MemberDef With {.Name = pn, .Type = t, .Dims = ParseDims(CStr(p.Attribute("Dimensions"))), .Def = Decorated(p, "DefaultData")})
                If CStr(p.Attribute("Required")) = "true" Then td.Required.Add(New ParamDef With {.Name = pn, .Usage = usage, .Type = t})
            Next
            For Each lt In a.Elements("LocalTags").Elements("LocalTag")
                td.Members.Add(New MemberDef With {.Name = CStr(lt.Attribute("Name")), .Type = CStr(lt.Attribute("DataType")).ToUpperInvariant(), .Dims = ParseDims(CStr(lt.Attribute("Dimensions"))), .Def = Decorated(lt, "DefaultData")})
            Next
            TypeDefs(td.Name) = td
        Next
        ' AOI routines are parsed after every type is known
        For Each a In c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition")
            Dim td = TypeDefs(CStr(a.Attribute("Name")))
            For Each rx In a.Elements("Routines").Elements("Routine")
                Dim rt = ParseRoutine(rx, "AOI " & td.Name)
                td.Routines(rt.Name) = rt
            Next
        Next

        For Each m In c.Elements("Modules").Elements("Module")
            Modules(CStr(m.Attribute("Name"))) = CStr(m.Attribute("CatalogNumber"))
        Next

        LoadTags(c.Element("Tags"), Tags, Aliases, "")
        For Each px In c.Elements("Programs").Elements("Program")
            Dim pg As New EmuProgram With {.Name = CStr(px.Attribute("Name")), .Main = CStr(px.Attribute("MainRoutineName"))}
            LoadTags(px.Element("Tags"), pg.Tags, pg.Aliases, pg.Name & ".")
            For Each rx In px.Elements("Routines").Elements("Routine")
                Dim rt = ParseRoutine(rx, pg.Name)
                pg.Routines(rt.Name) = rt
            Next
            Programs(pg.Name) = pg
        Next
        For Each tx In c.Elements("Tasks").Elements("Task")
            Dim t As New EmuTask With {.Name = CStr(tx.Attribute("Name")), .Periodic = (CStr(tx.Attribute("Type")) <> "CONTINUOUS")}
            If t.Periodic Then t.RateMs = ParseNum(If(CStr(tx.Attribute("Rate")), "100"))
            If CStr(tx.Attribute("Type")) = "EVENT" Then
                LoadWarnings.Add("task " & t.Name & " is an EVENT task: not run")
                Continue For
            End If
            For Each sp In tx.Elements("ScheduledPrograms").Elements("ScheduledProgram")
                t.Programs.Add(CStr(sp.Attribute("Name")))
            Next
            Tasks.Add(t)
        Next

        ' S:FS first-scan bit, and the drive models
        _firstScan = MakeNode("BOOL", Nothing)
        Tags("S:FS") = _firstScan
        For Each kv In Modules
            If kv.Value IsNot Nothing AndAlso kv.Value.IndexOf("PowerFlex 525", StringComparison.OrdinalIgnoreCase) >= 0 Then
                _drives.Add(New Node() {DynStruct(kv.Key & ":I"), DynStruct(kv.Key & ":O")})
            End If
        Next
    End Sub

    Private Function DynStruct(name As String) As Node
        Dim n As Node = Nothing
        If Not Tags.TryGetValue(name, n) Then
            n = New Node With {.T = "DYN", .K = 1, .Dyn = True, .M = New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)}
            Tags(name) = n
        End If
        Return n
    End Function

    Private Shared Function Decorated(parent As XElement, elName As String) As XElement
        Dim d = parent.Elements(elName).FirstOrDefault(Function(x) CStr(x.Attribute("Format")) = "Decorated")
        If d Is Nothing Then Return Nothing
        Return d.Elements().FirstOrDefault()
    End Function

    Private Sub LoadTags(tagsEl As XElement, tags As Dictionary(Of String, Node), aliases As Dictionary(Of String, CPath), prefix As String)
        If tagsEl Is Nothing Then Return
        For Each t In tagsEl.Elements("Tag")
            Dim nm = CStr(t.Attribute("Name"))
            Try
                If CStr(t.Attribute("TagType")) = "Alias" Then
                    aliases(nm) = CPath.Parse(CStr(t.Attribute("AliasFor")))
                    Continue For
                End If
                Dim n = MakeNode(CStr(t.Attribute("DataType")), ParseDims(CStr(t.Attribute("Dimensions"))))
                Dim d = Decorated(t, "Data")
                If d IsNot Nothing Then
                    Apply(n, d)
                Else
                    Dim s = t.Elements("Data").FirstOrDefault(Function(x) CStr(x.Attribute("Format")) = "String")
                    If s IsNot Nothing Then SetString(n, Unquote(s.Value))
                End If
                tags(nm) = n
            Catch ex As Exception
                LoadWarnings.Add("tag " & prefix & nm & ": " & ex.Message)
            End Try
        Next
    End Sub

    Private Shared Function Unquote(s As String) As String
        s = s.Trim()
        If s.Length >= 2 AndAlso s.StartsWith("'") AndAlso s.EndsWith("'") Then s = s.Substring(1, s.Length - 2)
        Return s
    End Function

    Public Function MakeNode(type As String, dims As Integer()) As Node
        Dim t = If(type, "DINT").ToUpperInvariant()
        If t = "BIT" Then t = "BOOL"
        If dims IsNot Nothing AndAlso dims.Length > 0 Then
            Dim total = 1
            For Each d In dims
                total *= d
            Next
            Dim arr As New Node With {.T = t, .K = 2, .ET = t, .Dims = dims, .E = New List(Of Node)(total)}
            For i = 1 To total
                arr.E.Add(MakeNode(t, Nothing))
            Next
            Return arr
        End If
        If IsAtomic(t) Then Return New Node With {.T = t, .K = 0}
        Dim n As New Node With {.T = t, .K = 1, .M = New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)}
        Dim td As TypeDef = Nothing
        If TypeDefs.TryGetValue(t, td) Then
            For Each m In td.Members
                Dim mn = MakeNode(m.Type, m.Dims)
                If m.Def IsNot Nothing Then
                    Try
                        Apply(mn, m.Def)
                    Catch
                    End Try
                End If
                n.M(m.Name) = mn
            Next
            n.Dyn = td.Open
        Else
            n.Dyn = True   ' a type the export does not define (module or motion data): members appear on first use
        End If
        Return n
    End Function

    ' Initial values from <Data Format="Decorated">.
    Private Sub Apply(n As Node, x As XElement)
        Select Case x.Name.LocalName
            Case "DataValue", "DataValueMember"
                If n.K = 0 Then
                    n.V = Coerce(n.T, ParseNum(CStr(x.Attribute("Value"))))
                ElseIf n.K = 1 AndAlso n.M.ContainsKey("LEN") AndAlso n.M.ContainsKey("DATA") Then
                    SetString(n, Unquote(x.Value))
                End If
            Case "Structure", "StructureMember"
                If n.K <> 1 Then Return
                For Each ch In x.Elements()
                    Dim nm = CStr(ch.Attribute("Name"))
                    If nm Is Nothing Then Continue For
                    Dim m As Node = Nothing
                    If Not n.M.TryGetValue(nm, m) Then
                        m = MakeNode(If(CStr(ch.Attribute("DataType")), "DINT"), If(ch.Name.LocalName = "ArrayMember", ParseDims(CStr(ch.Attribute("Dimensions"))), Nothing))
                        n.M(nm) = m
                    End If
                    Apply(m, ch)
                Next
            Case "Array", "ArrayMember"
                If n.K <> 2 Then Return
                For Each el In x.Elements("Element")
                    Dim idx = FlatIndex(n, CStr(el.Attribute("Index")).Trim("["c, "]"c).Split(","c).Select(Function(s) Integer.Parse(s.Trim(), Inv)).ToArray())
                    If idx < 0 OrElse idx >= n.E.Count Then Continue For
                    If el.Attribute("Value") IsNot Nothing Then
                        If n.E(idx).K = 0 Then n.E(idx).V = Coerce(n.E(idx).T, ParseNum(CStr(el.Attribute("Value"))))
                    Else
                        Dim st = el.Elements().FirstOrDefault()
                        If st IsNot Nothing Then Apply(n.E(idx), st)
                    End If
                Next
        End Select
    End Sub

    Private Shared Function FlatIndex(arr As Node, idx As Integer()) As Integer
        If idx.Length = 1 OrElse arr.Dims Is Nothing Then Return idx(0)
        Dim f = 0
        For i = 0 To idx.Length - 1
            f = f * If(i < arr.Dims.Length, arr.Dims(i), 1) + idx(i)
        Next
        Return f
    End Function

    Public Shared Sub SetString(n As Node, s As String)
        If n.K <> 1 OrElse Not n.M.ContainsKey("DATA") Then Return
        Dim data = n.M("DATA")
        Dim len = Math.Min(s.Length, data.E.Count)
        For i = 0 To data.E.Count - 1
            data.E(i).V = If(i < len, Coerce("SINT", AscW(s(i)) And 255), 0)
        Next
        n.M("LEN").V = len
    End Sub

    Public Shared Function GetString(n As Node) As String
        Dim data = n.M("DATA")
        Dim len = Math.Max(0, Math.Min(CInt(n.M("LEN").V), data.E.Count))
        Dim sb As New StringBuilder()
        For i = 0 To len - 1
            sb.Append(ChrW(CInt(data.E(i).V) And 255))
        Next
        Return sb.ToString()
    End Function

    Public Shared Function IsString(n As Node) As Boolean
        Return n.K = 1 AndAlso Not n.Dyn AndAlso n.M.Count = 2 AndAlso n.M.ContainsKey("LEN") AndAlso n.M.ContainsKey("DATA")
    End Function

    Private Function ParseRoutine(rx As XElement, owner As String) As EmuRoutine
        Dim rt As New EmuRoutine With {.Name = CStr(rx.Attribute("Name"))}
        Dim type = CStr(rx.Attribute("Type"))
        If type = "ST" Then
            rt.IsSt = True
            Dim sb As New StringBuilder()
            For Each ln In rx.Descendants("Line")
                sb.Append(ln.Value).Append(vbLf)
            Next
            Try
                rt.Stmts = StParser.ParseAll(sb.ToString())
                _stCount += 1
            Catch ex As Exception
                rt.Stmts = New List(Of Stmt)
                LoadWarnings.Add(owner & "/" & rt.Name & " (ST) did not parse, routine skipped: " & ex.Message)
            End Try
        ElseIf type = "RLL" Then
            For Each rg In rx.Descendants("Rung")
                Dim txt = rg.Elements("Text").Select(Function(t) t.Value).FirstOrDefault()
                Try
                    rt.Rungs.Add(RungParser.Parse(If(txt, "")))
                    _rungCount += 1
                Catch ex As Exception
                    rt.Rungs.Add(New List(Of RElem))
                    LoadWarnings.Add(owner & "/" & rt.Name & " rung " & CStr(rg.Attribute("Number")) & " did not parse, rung skipped: " & ex.Message)
                End Try
            Next
        Else
            LoadWarnings.Add(owner & "/" & rt.Name & " is " & type & ": not emulated, routine skipped")
        End If
        Return rt
    End Function

    ' ================================== tag resolution =======================================
    Private Shared Function NewDyn(nxt As PStep) As Node
        If nxt Is Nothing OrElse nxt.Bit >= 0 Then Return New Node With {.T = "DYN", .K = 0}
        If nxt.Name Is Nothing Then Return New Node With {.T = "DYN", .K = 2, .ET = "DYN", .Dyn = True, .E = New List(Of Node)}
        Return New Node With {.T = "DYN", .K = 1, .Dyn = True, .M = New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)}
    End Function

    Private Function LookupIn(tags As Dictionary(Of String, Node), aliases As Dictionary(Of String, CPath), name As String, scope As Ctx, ByRef r As Ref) As Boolean
        Dim n As Node = Nothing
        If tags.TryGetValue(name, n) Then
            r = New Ref With {.N = n, .Bit = -1}
            Return True
        End If
        Dim a As CPath = Nothing
        If aliases.TryGetValue(name, a) Then
            r = Resolve(a, scope)
            Return True
        End If
        Return False
    End Function

    Private Function Lookup(name As String, c As Ctx, ByRef r As Ref) As Boolean
        If c IsNot Nothing Then
            If c.Frame IsNot Nothing Then
                If c.Frame.InOut.TryGetValue(name, r) Then Return True
                Dim m As Node = Nothing
                If c.Frame.Inst.M.TryGetValue(name, m) Then
                    r = New Ref With {.N = m, .Bit = -1}
                    Return True
                End If
            End If
            If c.Prog IsNot Nothing AndAlso LookupIn(c.Prog.Tags, c.Prog.Aliases, name, New Ctx With {.Prog = c.Prog}, r) Then Return True
        End If
        Return LookupIn(Tags, Aliases, name, Nothing, r)
    End Function

    Public Function Resolve(p As CPath, c As Ctx) As Ref
        Dim noFrame = (c Is Nothing OrElse c.Frame Is Nothing)
        If p.Cached AndAlso noFrame Then Return p.CacheRef
        Dim steps = p.Steps
        Dim r As New Ref With {.Bit = -1}
        Dim i As Integer
        Dim first = steps(0).Name
        If first.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) Then
            Dim pg As EmuProgram = Nothing
            If Not Programs.TryGetValue(first.Substring(8), pg) Then Throw New KeyNotFoundException("no program '" & first.Substring(8) & "'")
            If steps.Count < 2 OrElse steps(1).Name Is Nothing Then Throw New FormatException("bad path " & p.Raw)
            If Not LookupIn(pg.Tags, pg.Aliases, steps(1).Name, New Ctx With {.Prog = pg}, r) Then Throw New KeyNotFoundException("no tag '" & steps(1).Name & "' in " & first)
            i = 2
        Else
            If Not Lookup(first, c, r) Then
                If c IsNot Nothing AndAlso c.Frame IsNot Nothing Then Throw New KeyNotFoundException("'" & first & "' is not a parameter or local tag of " & c.Frame.Def.Name)
                r = New Ref With {.N = NewDyn(If(steps.Count > 1, steps(1), Nothing)), .Bit = -1}
                Tags(first) = r.N
                Undefined.Add(first)
            End If
            i = 1
        End If
        While i < steps.Count
            Dim s = steps(i)
            Dim nxt = If(i + 1 < steps.Count, steps(i + 1), Nothing)
            If s.Name IsNot Nothing Then
                If r.Bit >= 0 Then Throw New FormatException("nothing can follow a bit in " & p.Raw)
                If s.Bit >= 0 AndAlso r.N.K = 0 Then
                    r.Bit = s.Bit
                Else
                    If r.N.K = 0 AndAlso r.N.T = "DYN" Then
                        r.N.K = 1
                        r.N.Dyn = True
                        r.N.M = New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)
                    End If
                    If r.N.K <> 1 Then Throw New InvalidOperationException("'" & s.Name & "' asked of something that is not a structure in " & p.Raw)
                    Dim m As Node = Nothing
                    If Not r.N.M.TryGetValue(s.Name, m) Then
                        If Not r.N.Dyn Then Throw New KeyNotFoundException("no member '" & s.Name & "' in " & r.N.T & " (" & p.Raw & ")")
                        m = NewDyn(nxt)
                        r.N.M(s.Name) = m
                    End If
                    r.N = m
                    r.Arr = Nothing
                End If
            Else
                If r.N.K = 0 AndAlso r.N.T = "DYN" AndAlso r.Bit < 0 Then
                    r.N.K = 2
                    r.N.Dyn = True
                    r.N.ET = "DYN"
                    r.N.E = New List(Of Node)
                End If
                If r.N.K = 0 AndAlso s.Idx.Count = 1 AndAlso r.Bit < 0 Then
                    r.Bit = CInt(s.Idx(0).Ev(Me, c).D)   ' Tag.[n] : bit by number
                    If r.Bit < 0 OrElse r.Bit > 63 Then Throw New IndexOutOfRangeException("bit " & r.Bit.ToString() & " in " & p.Raw)
                    i += 1
                    Continue While
                End If
                If r.N.K <> 2 Then Throw New InvalidOperationException("index on something that is not an array in " & p.Raw)
                Dim flat = 0
                For k = 0 To s.Idx.Count - 1
                    Dim v = CInt(Math.Round(s.Idx(k).Ev(Me, c).D))
                    flat = If(k = 0, v, flat * If(r.N.Dims IsNot Nothing AndAlso k < r.N.Dims.Length, r.N.Dims(k), 1) + v)
                Next
                If flat < 0 OrElse (flat >= r.N.E.Count AndAlso (Not r.N.Dyn OrElse flat > 65535)) Then
                    Throw New IndexOutOfRangeException("index " & flat.ToString() & " out of range (" & r.N.E.Count.ToString() & " elements) in " & p.Raw)
                End If
                While r.N.E.Count <= flat
                    r.N.E.Add(NewDyn(nxt))
                End While
                r.Arr = r.N
                r.Idx = flat
                r.N = r.N.E(flat)
            End If
            i += 1
        End While
        If p.Simple AndAlso noFrame Then
            p.Cached = True
            p.CacheRef = r
        End If
        Return r
    End Function

    Public Function ResolveText(path As String) As Ref
        Return Resolve(CPath.Parse(path), Nothing)
    End Function

    ' ================================== scanning =============================================
    Public Sub Scan()
        Dim t0 = _clock.Elapsed.TotalMilliseconds
        NowMs = _clock.ElapsedMilliseconds
        Dim dt = If(ScanCount = 0, 0.0, (NowMs - _lastMs) / 1000.0)
        _lastMs = NowMs
        _firstScan.V = If(ScanCount = 0, 1, 0)
        For Each t In Tasks
            If t.Periodic Then
                If ScanCount = 0 Then t.NextDue = NowMs + CLng(t.RateMs)
                If NowMs < t.NextDue Then Continue For
                t.NextDue += CLng(Math.Max(1, t.RateMs))
                If t.NextDue < NowMs Then t.NextDue = NowMs + CLng(t.RateMs)
            End If
            For Each pn In t.Programs
                Dim pg As EmuProgram = Nothing
                If Not Programs.TryGetValue(pn, pg) Then Continue For
                Dim rt As EmuRoutine = Nothing
                If pg.Main Is Nothing OrElse Not pg.Routines.TryGetValue(pg.Main, rt) Then Continue For
                ExecRoutine(rt, New Ctx With {.Prog = pg}, pg.Name)
            Next
        Next
        If DriveModels Then Models(dt)
        ScanCount += 1
        LastScanMs = _clock.Elapsed.TotalMilliseconds - t0
    End Sub

    Private Sub AddErr(where As String, ex As Exception)
        If Errors.Count < 200 AndAlso Not Errors.ContainsKey(where) Then Errors(where) = ex.Message
    End Sub

    Public Sub ExecRoutine(rt As EmuRoutine, c As Ctx, owner As String)
        If c.Depth > 24 Then Throw New InvalidOperationException("JSR nesting too deep")
        c.Depth += 1
        Try
            If rt.IsSt Then
                For i = 0 To rt.Stmts.Count - 1
                    Try
                        rt.Stmts(i).Run(Me, c)
                    Catch ex As Exception
                        AddErr(owner & "/" & rt.Name & " ST statement " & (i + 1).ToString(), ex)
                    End Try
                    If c.Ret Then Exit For
                Next
                c.Ret = False
                c.Brk = False
            Else
                For i = 0 To rt.Rungs.Count - 1
                    Try
                        ExecSeq(rt.Rungs(i), True, c)
                    Catch ex As Exception
                        AddErr(owner & "/" & rt.Name & " rung " & i.ToString(), ex)
                    End Try
                Next
            End If
        Finally
            c.Depth -= 1
        End Try
    End Sub

    Private Function ExecSeq(seq As List(Of RElem), rin As Boolean, c As Ctx) As Boolean
        For Each e In seq
            If e.Legs IsNot Nothing Then
                Dim res = False
                For Each leg In e.Legs
                    If ExecSeq(leg, rin, c) Then res = True
                Next
                rin = res
            Else
                rin = Exec(e, rin, c)
            End If
        Next
        Return rin
    End Function

    ' ---- argument helpers ----
    Private Function AV(e As RElem, i As Integer, c As Ctx) As Val
        If e.X(i) Is Nothing Then e.X(i) = ExprParser.Parse(e.Args(i))
        Return e.X(i).Ev(Me, c)
    End Function
    Private Function AR(e As RElem, i As Integer, c As Ctx) As Ref
        If e.P(i) Is Nothing Then e.P(i) = CPath.Parse(e.Args(i))
        Return Resolve(e.P(i), c)
    End Function
    Private Function Mem(n As Node, name As String, Optional t As String = "DINT") As Node
        If n.K = 0 AndAlso n.T = "DYN" Then
            n.K = 1
            n.Dyn = True
            n.M = New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)
        End If
        If n.K <> 1 Then Throw New InvalidOperationException("expected a structure with member " & name)
        Dim m As Node = Nothing
        If Not n.M.TryGetValue(name, m) Then
            m = MakeNode(t, Nothing)
            n.M(name) = m
        End If
        Return m
    End Function
    Private Shared Function B(d As Double) As Boolean
        Return d <> 0
    End Function
    Private Sub Need(e As RElem, n As Integer)
        If e.Args.Length < n Then Throw New ArgumentException(e.Name & " needs " & n.ToString() & " operands")
    End Sub

    Private Shared Function Divide(a As Val, b As Val) As Double
        If a.K <> 2 AndAlso b.K <> 2 Then
            If b.D = 0 Then Return 0
            Return Math.Truncate(a.D / b.D)
        End If
        Return a.D / b.D
    End Function

    Private Shared Function Cmp(op As String, a As Val, b As Val) As Boolean
        Dim x = a.D, y = b.D
        If a.K = 2 OrElse b.K = 2 Then
            x = CDbl(CSng(x))
            y = CDbl(CSng(y))
        End If
        Select Case op
            Case "EQ" : Return x = y
            Case "NE" : Return x <> y
            Case "GT" : Return x > y
            Case "GE" : Return x >= y
            Case "LT" : Return x < y
        End Select
        Return x <= y
    End Function

    Public Sub CopyNode(s As Node, d As Node)
        If d.K = 0 Then
            If s.K = 0 Then d.V = Coerce(d.T, s.V)
        ElseIf d.K = 1 Then
            If s.K <> 1 Then Return
            For Each kv In If(d.Dyn, s.M, d.M).ToList()
                Dim sm As Node = Nothing, dm As Node = Nothing
                If Not s.M.TryGetValue(kv.Key, sm) Then Continue For
                If Not d.M.TryGetValue(kv.Key, dm) Then
                    If Not d.Dyn Then Continue For
                    dm = If(sm.K = 0, New Node With {.T = sm.T, .K = 0}, MakeNode(sm.T, sm.Dims))
                    d.M(kv.Key) = dm
                End If
                CopyNode(sm, dm)
            Next
        ElseIf s.K = 2 Then
            For i = 0 To Math.Min(s.E.Count, d.E.Count) - 1
                CopyNode(s.E(i), d.E(i))
            Next
        End If
    End Sub

    Private Sub Zero(n As Node, v As Double)
        If n.K = 0 Then
            n.V = Coerce(n.T, v)
        ElseIf n.K = 1 Then
            For Each m In n.M.Values
                Zero(m, v)
            Next
        Else
            For Each m In n.E
                Zero(m, v)
            Next
        End If
    End Sub

    ' ---- timers ----
    Private Sub Ton(t As Node, rin As Boolean, retentive As Boolean)
        Dim acc = Mem(t, "ACC"), pre = Mem(t, "PRE"), en = Mem(t, "EN", "BOOL"), tt = Mem(t, "TT", "BOOL"), dn = Mem(t, "DN", "BOOL")
        If rin Then
            If dn.V = 0 Then
                If t.Flag Then acc.V = Coerce("DINT", acc.V + (NowMs - t.Aux))
                If acc.V >= pre.V Then
                    dn.V = 1
                    tt.V = 0
                Else
                    tt.V = 1
                End If
            End If
            t.Aux = NowMs
            t.Flag = True
            en.V = 1
        Else
            en.V = 0
            tt.V = 0
            t.Flag = False
            If Not retentive Then
                dn.V = 0
                acc.V = 0
            End If
        End If
    End Sub

    Private Sub Tof(t As Node, rin As Boolean)
        Dim acc = Mem(t, "ACC"), pre = Mem(t, "PRE"), en = Mem(t, "EN", "BOOL"), tt = Mem(t, "TT", "BOOL"), dn = Mem(t, "DN", "BOOL")
        If rin Then
            en.V = 1
            tt.V = 0
            dn.V = 1
            acc.V = 0
            t.Flag = False
        Else
            en.V = 0
            If dn.V <> 0 Then
                If t.Flag Then acc.V = Coerce("DINT", acc.V + (NowMs - t.Aux))
                t.Aux = NowMs
                t.Flag = True
                If acc.V >= pre.V Then
                    dn.V = 0
                    tt.V = 0
                    t.Flag = False
                Else
                    tt.V = 1
                End If
            End If
        End If
    End Sub

    ' ---- motion (one simple axis model) ----
    Private Function Ax(axis As Node) As AxState
        Dim a As AxState = Nothing
        If Not _axes.TryGetValue(axis, a) Then
            a = New AxState With {.Axis = axis}
            _axes(axis) = a
        End If
        Return a
    End Function

    Private Function Rising(ctrl As Node, rin As Boolean) As Boolean
        Dim en = Mem(ctrl, "EN", "BOOL")
        Dim rise = rin AndAlso en.V = 0
        en.V = If(rin, 1, 0)
        Return rise
    End Function

    ' ================================== instructions =========================================
    Public Function Exec(e As RElem, rin As Boolean, c As Ctx) As Boolean
        Select Case e.Name
            Case "XIC" : Return rin AndAlso B(GetD(AR(e, 0, c)))
            Case "XIO" : Return rin AndAlso Not B(GetD(AR(e, 0, c)))
            Case "OTE"
                SetD(AR(e, 0, c), If(rin, 1, 0))
                Return rin
            Case "OTL"
                If rin Then SetD(AR(e, 0, c), 1)
                Return rin
            Case "OTU"
                If rin Then SetD(AR(e, 0, c), 0)
                Return rin
            Case "ONS"
                Dim r = AR(e, 0, c)
                Dim was = B(GetD(r))
                SetD(r, If(rin, 1, 0))
                Return rin AndAlso Not was
            Case "OSR", "OSF"
                Need(e, 2)
                Dim st = AR(e, 0, c)
                Dim was = B(GetD(st))
                SetD(st, If(rin, 1, 0))
                SetD(AR(e, 1, c), If(If(e.Name = "OSR", rin AndAlso Not was, Not rin AndAlso was), 1, 0))
                Return rin
            Case "NOP" : Return rin
            Case "AFI" : Return False
            Case "TON" : Ton(AR(e, 0, c).N, rin, False) : Return rin
            Case "RTO" : Ton(AR(e, 0, c).N, rin, True) : Return rin
            Case "TOF" : Tof(AR(e, 0, c).N, rin) : Return rin
            Case "CTU", "CTD"
                Dim t = AR(e, 0, c).N
                Dim flag = Mem(t, If(e.Name = "CTU", "CU", "CD"), "BOOL")
                Dim acc = Mem(t, "ACC")
                If rin AndAlso flag.V = 0 Then acc.V = Coerce("DINT", acc.V + If(e.Name = "CTU", 1, -1))
                flag.V = If(rin, 1, 0)
                Mem(t, "DN", "BOOL").V = If(acc.V >= Mem(t, "PRE").V, 1, 0)
                Return rin
            Case "RES"
                If rin Then
                    Dim t = AR(e, 0, c).N
                    If t.K = 1 Then
                        For Each nm In New String() {"ACC", "EN", "TT", "DN", "CU", "CD", "OV", "UN"}
                            Dim m As Node = Nothing
                            If t.M.TryGetValue(nm, m) AndAlso m.K = 0 Then m.V = 0
                        Next
                        t.Flag = False
                    End If
                End If
                Return rin
            Case "MOVE", "MOV"
                If rin Then SetD(AR(e, 1, c), AV(e, 0, c).D)
                Return rin
            Case "CLR"
                If rin Then SetD(AR(e, 0, c), 0)
                Return rin
            Case "EQ", "EQU" : Return rin AndAlso Cmp("EQ", AV(e, 0, c), AV(e, 1, c))
            Case "NE", "NEQ" : Return rin AndAlso Cmp("NE", AV(e, 0, c), AV(e, 1, c))
            Case "GT", "GRT" : Return rin AndAlso Cmp("GT", AV(e, 0, c), AV(e, 1, c))
            Case "GE", "GEQ" : Return rin AndAlso Cmp("GE", AV(e, 0, c), AV(e, 1, c))
            Case "LT", "LES" : Return rin AndAlso Cmp("LT", AV(e, 0, c), AV(e, 1, c))
            Case "LE", "LEQ" : Return rin AndAlso Cmp("LE", AV(e, 0, c), AV(e, 1, c))
            Case "LIMIT", "LIM"
                If Not rin Then Return False
                Dim lo = AV(e, 0, c), t = AV(e, 1, c), hi = AV(e, 2, c)
                If Cmp("LE", lo, hi) Then Return Cmp("GE", t, lo) AndAlso Cmp("LE", t, hi)
                Return Cmp("GE", t, lo) OrElse Cmp("LE", t, hi)
            Case "CMP" : Return rin AndAlso B(AV(e, 0, c).D)
            Case "ADD"
                If rin Then SetD(AR(e, 2, c), AV(e, 0, c).D + AV(e, 1, c).D)
                Return rin
            Case "SUB"
                If rin Then SetD(AR(e, 2, c), AV(e, 0, c).D - AV(e, 1, c).D)
                Return rin
            Case "MUL"
                If rin Then SetD(AR(e, 2, c), AV(e, 0, c).D * AV(e, 1, c).D)
                Return rin
            Case "DIV"
                If rin Then SetD(AR(e, 2, c), Divide(AV(e, 0, c), AV(e, 1, c)))
                Return rin
            Case "MOD"
                If rin Then
                    Dim a = AV(e, 0, c).D, d = AV(e, 1, c).D
                    SetD(AR(e, 2, c), If(d = 0, 0, a - d * Math.Truncate(a / d)))
                End If
                Return rin
            Case "NEG"
                If rin Then SetD(AR(e, 1, c), -AV(e, 0, c).D)
                Return rin
            Case "ABS"
                If rin Then SetD(AR(e, 1, c), Math.Abs(AV(e, 0, c).D))
                Return rin
            Case "TRUNC", "TRN"
                If rin Then SetD(AR(e, 1, c), Math.Truncate(AV(e, 0, c).D))
                Return rin
            Case "SQR", "SQRT"
                If rin Then SetD(AR(e, 1, c), Math.Sqrt(AV(e, 0, c).D))
                Return rin
            Case "CPT"
                If rin Then SetD(AR(e, 0, c), AV(e, 1, c).D)
                Return rin
            Case "MVM"
                If rin Then
                    Dim d = AR(e, 2, c)
                    Dim mask = ToL(AV(e, 1, c).D)
                    SetD(d, (ToL(GetD(d)) And Not mask) Or (ToL(AV(e, 0, c).D) And mask))
                End If
                Return rin
            Case "COP", "CPS"
                If rin Then
                    Dim s = AR(e, 0, c), d = AR(e, 1, c)
                    Dim len = Math.Max(1, CInt(AV(e, 2, c).D))
                    If d.Arr IsNot Nothing AndAlso s.Arr IsNot Nothing Then
                        For k = 0 To len - 1
                            If d.Idx + k >= d.Arr.E.Count OrElse s.Idx + k >= s.Arr.E.Count Then Exit For
                            CopyNode(s.Arr.E(s.Idx + k), d.Arr.E(d.Idx + k))
                        Next
                    ElseIf d.N.K = 2 AndAlso s.N.K = 2 Then
                        For k = 0 To Math.Min(len, Math.Min(s.N.E.Count, d.N.E.Count)) - 1
                            CopyNode(s.N.E(k), d.N.E(k))
                        Next
                    Else
                        CopyNode(s.N, d.N)
                    End If
                End If
                Return rin
            Case "FLL"
                If rin Then
                    Dim v = AV(e, 0, c).D
                    Dim d = AR(e, 1, c)
                    Dim len = Math.Max(1, CInt(AV(e, 2, c).D))
                    If d.Arr IsNot Nothing Then
                        For k = 0 To len - 1
                            If d.Idx + k >= d.Arr.E.Count Then Exit For
                            Zero(d.Arr.E(d.Idx + k), v)
                        Next
                    Else
                        Zero(d.N, v)
                    End If
                End If
                Return rin
            Case "JSR"
                If rin Then
                    If c.Frame IsNot Nothing OrElse c.Prog Is Nothing Then Throw New InvalidOperationException("JSR inside an add-on instruction")
                    Dim rt As EmuRoutine = Nothing
                    If Not c.Prog.Routines.TryGetValue(e.Args(0), rt) Then Throw New KeyNotFoundException("JSR: no routine '" & e.Args(0) & "' in " & c.Prog.Name)
                    ExecRoutine(rt, c, c.Prog.Name)
                End If
                Return rin
            Case "SBR", "RET", "TND", "UID", "UIE" : Return rin
            Case "MSG"
                ' No network: every message "completes" one scan after it is enabled. No data moves.
                Dim m = AR(e, 0, c).N
                Dim en = Mem(m, "EN", "BOOL"), dn = Mem(m, "DN", "BOOL")
                If rin Then
                    If en.V = 0 Then
                        en.V = 1
                        dn.V = 0
                        Mem(m, "ER", "BOOL").V = 0
                        m.Flag = True
                    ElseIf m.Flag Then
                        dn.V = 1
                        m.Flag = False
                    End If
                ElseIf dn.V <> 0 Then
                    en.V = 0
                End If
                Return rin
            Case "GSV"
                If rin Then Gsv(e, c)
                Return rin
            Case "SSV" : Return rin
            Case "MSO", "MSF", "MAFR", "MASR", "MAJ", "MAS", "MAM", "MAH", "MRP"
                Motion(e, rin, c)
                Return rin
            Case "TONR", "TOFR", "RTOR"
                Dim t = AR(e, 0, c).N
                Dim te = B(Mem(t, "TimerEnable", "BOOL").V)
                If B(Mem(t, "Reset", "BOOL").V) Then
                    Mem(t, "ACC").V = 0
                    Mem(t, "DN", "BOOL").V = 0
                    Mem(t, "TT", "BOOL").V = 0
                    Mem(t, "EN", "BOOL").V = If(te, 1, 0)
                    t.Flag = False
                ElseIf e.Name = "TOFR" Then
                    Tof(t, te)
                Else
                    Ton(t, te, e.Name = "RTOR")
                End If
                Return rin
            Case "SCL"
                Dim t = AR(e, 0, c).N
                Dim rawMax = Mem(t, "InRawMax", "REAL").V, rawMin = Mem(t, "InRawMin", "REAL").V
                Dim euMax = Mem(t, "InEUMax", "REAL").V, euMin = Mem(t, "InEUMin", "REAL").V
                Dim span = rawMax - rawMin
                Mem(t, "Out", "REAL").V = Coerce("REAL", If(span = 0, euMin, (Mem(t, "In", "REAL").V - rawMin) * (euMax - euMin) / span + euMin))
                Return rin
        End Select
        Dim td As TypeDef = Nothing
        If TypeDefs.TryGetValue(e.Name, td) AndAlso td.IsAoi Then Return CallAoi(td, e, rin, c)
        Dim n = 0
        Unsupported.TryGetValue(e.Name, n)
        Unsupported(e.Name) = n + 1
        Return rin
    End Function

    Private Sub Gsv(e As RElem, c As Ctx)
        Need(e, 4)
        Dim cls = e.Args(0).ToUpperInvariant(), attr = e.Args(2).ToUpperInvariant()
        If cls = "MODULE" Then
            If attr = "ENTRYSTATUS" Then
                SetD(AR(e, 3, c), If(ModuleOffline.Contains(e.Args(1)), 0, 16384))   ' 16#4000 = running
            ElseIf attr = "FAULTCODE" OrElse attr = "FAULTINFO" Then
                SetD(AR(e, 3, c), If(ModuleOffline.Contains(e.Args(1)), 516, 0))
            End If
        ElseIf cls = "WALLCLOCKTIME" AndAlso (attr = "LOCALDATETIME" OrElse attr = "DATETIME") Then
            Dim d = AR(e, 3, c)
            Dim arr = If(d.Arr, If(d.N.K = 2, d.N, Nothing))
            If arr Is Nothing Then Return
            Dim now = DateTime.Now
            Dim v = New Double() {now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, now.Millisecond * 1000}
            For k = 0 To 6
                If d.Idx + k < arr.E.Count AndAlso arr.E(d.Idx + k).K = 0 Then arr.E(d.Idx + k).V = Coerce(arr.E(d.Idx + k).T, v(k))
            Next
        Else
            Dim key = "GSV " & e.Args(0) & "." & e.Args(2)
            Dim n = 0
            Unsupported.TryGetValue(key, n)
            Unsupported(key) = n + 1
        End If
    End Sub

    Private Sub Motion(e As RElem, rin As Boolean, c As Ctx)
        Need(e, 2)
        Dim axis = AR(e, 0, c).N
        Dim ctrl = AR(e, 1, c).N
        If Not Rising(ctrl, rin) Then Return
        Dim a = Ax(axis)
        Mem(ctrl, "ER", "BOOL").V = 0
        Mem(ctrl, "DN", "BOOL").V = 1
        Select Case e.Name
            Case "MSO"
                Mem(axis, "DriveEnableStatus", "DYN").V = 1
                Mem(axis, "ServoActionStatus", "DYN").V = 1
            Case "MSF"
                Mem(axis, "DriveEnableStatus", "DYN").V = 0
                Mem(axis, "ServoActionStatus", "DYN").V = 0
                a.JogVel = 0
                a.Moving = False
            Case "MAFR", "MASR"
                Mem(axis, "AxisFault", "DYN").V = 0
            Case "MAJ"
                Need(e, 4)
                a.JogVel = Math.Abs(AV(e, 3, c).D) * If(AV(e, 2, c).D = 0, 1, -1)
                Mem(axis, "JogStatus", "DYN").V = 1
                Mem(ctrl, "IP", "BOOL").V = 1
            Case "MAS"
                a.JogVel = 0
                If a.Moving AndAlso a.MoveCtrl IsNot Nothing Then Mem(a.MoveCtrl, "IP", "BOOL").V = 0
                a.Moving = False
                Mem(axis, "JogStatus", "DYN").V = 0
                Mem(axis, "MoveStatus", "DYN").V = 0
                Mem(ctrl, "PC", "BOOL").V = 1
            Case "MAM"
                Need(e, 5)
                Dim pos = AV(e, 3, c).D
                a.Target = If(AV(e, 2, c).D = 1, Mem(axis, "ActualPosition", "DYN").V + pos, pos)
                a.Speed = Math.Abs(AV(e, 4, c).D)
                a.Moving = True
                a.MoveCtrl = ctrl
                Mem(axis, "MoveStatus", "DYN").V = 1
                Mem(ctrl, "IP", "BOOL").V = 1
                Mem(ctrl, "PC", "BOOL").V = 0
            Case "MAH"
                Mem(axis, "ActualPosition", "DYN").V = 0
                Mem(axis, "AxisHomedStatus", "DYN").V = 1
                Mem(ctrl, "PC", "BOOL").V = 1
            Case "MRP"
                Mem(ctrl, "PC", "BOOL").V = 1
        End Select
    End Sub

    Private Function CallAoi(td As TypeDef, e As RElem, rin As Boolean, c As Ctx) As Boolean
        Need(e, 1)
        Dim inst = AR(e, 0, c).N
        If inst.K <> 1 Then Throw New InvalidOperationException(td.Name & ": first operand must be its instance tag")
        Dim f As New Frame With {.Def = td, .Inst = inst}
        For k = 0 To td.Required.Count - 1
            Dim ai = k + 1
            If ai >= e.Args.Length Then Exit For
            Dim p = td.Required(k)
            If p.Usage = "Input" Then
                Dim m = Mem(inst, p.Name, p.Type)
                If m.K = 0 Then m.V = Coerce(m.T, AV(e, ai, c).D) Else CopyNode(AR(e, ai, c).N, m)
            ElseIf p.Usage = "InOut" Then
                f.InOut(p.Name) = AR(e, ai, c)
            End If
        Next
        Mem(inst, "EnableIn", "BOOL").V = If(rin, 1, 0)
        Dim eo = Mem(inst, "EnableOut", "BOOL")
        eo.V = If(rin, 1, 0)
        Dim cc As New Ctx With {.Frame = f, .Depth = c.Depth}
        Dim rt As EmuRoutine = Nothing
        If Not inst.Flag Then
            inst.Flag = True
            If td.Routines.TryGetValue("Prescan", rt) Then ExecRoutine(rt, cc, "AOI " & td.Name)
        End If
        If td.Routines.TryGetValue(If(rin, "Logic", "EnableInFalse"), rt) Then ExecRoutine(rt, cc, "AOI " & td.Name)
        If Not rin Then eo.V = 0
        For k = 0 To td.Required.Count - 1
            Dim ai = k + 1
            If ai >= e.Args.Length Then Exit For
            Dim p = td.Required(k)
            If p.Usage = "Output" AndAlso e.Args(ai) <> "" AndAlso e.Args(ai) <> "?" Then
                Dim m = Mem(inst, p.Name, p.Type)
                If m.K = 0 Then SetD(AR(e, ai, c), m.V) Else CopyNode(m, AR(e, ai, c).N)
            End If
        Next
        Return eo.V <> 0
    End Function

    ' ================================== device stand-ins =====================================
    Private Function MV(n As Node, name As String) As Node
        Return Mem(n, name, "DYN")
    End Function

    Private Sub Models(dt As Double)
        ' PowerFlex 525: runs while Start is held and Stop is clear; output frequency ramps at 30 Hz/s.
        For Each d In _drives
            Dim i = d(0), o = d(1)
            Dim flt = MV(i, "Faulted")
            If MV(o, "ClearFaults").V <> 0 Then flt.V = 0
            Dim active = MV(o, "Start").V <> 0 AndAlso MV(o, "Stop").V = 0 AndAlso flt.V = 0
            Dim target = If(active, MV(o, "FreqCommand").V, 0)
            Dim f = MV(i, "OutputFreq")
            Dim stepHz = 3000.0 * dt
            If Math.Abs(target - f.V) <= stepHz Then f.V = target Else f.V += Math.Sign(target - f.V) * stepHz
            f.V = Math.Round(f.V)
            MV(i, "Ready").V = If(flt.V = 0, 1, 0)
            MV(i, "Active").V = If(active OrElse f.V > 0, 1, 0)
            MV(i, "CommandFreq").V = MV(o, "FreqCommand").V
            MV(i, "AtReference").V = If(f.V = target, 1, 0)
            MV(i, "OutputCurrent").V = If(f.V > 0, 150, 0)
            MV(i, "OutputVoltage").V = Math.Round(f.V / 6000.0 * 2300.0)
            MV(i, "DriveTemp").V = 35
        Next
        ' Axis: jog integrates position; a move runs at constant speed to its target.
        For Each a In _axes.Values
            Dim pos = MV(a.Axis, "ActualPosition")
            Dim vel = 0.0
            If MV(a.Axis, "DriveEnableStatus").V = 0 Then
                a.JogVel = 0
                If a.Moving Then
                    a.Moving = False
                    MV(a.Axis, "MoveStatus").V = 0
                End If
            ElseIf a.Moving Then
                Dim stepU = a.Speed * dt
                If Math.Abs(a.Target - pos.V) <= stepU OrElse a.Speed = 0 Then
                    pos.V = a.Target
                    a.Moving = False
                    MV(a.Axis, "MoveStatus").V = 0
                    If a.MoveCtrl IsNot Nothing Then
                        Mem(a.MoveCtrl, "PC", "BOOL").V = 1
                        Mem(a.MoveCtrl, "IP", "BOOL").V = 0
                    End If
                Else
                    vel = Math.Sign(a.Target - pos.V) * a.Speed
                    pos.V += vel * dt
                End If
            ElseIf a.JogVel <> 0 Then
                vel = a.JogVel
                pos.V += vel * dt
            End If
            MV(a.Axis, "ActualVelocity").V = vel
            MV(a.Axis, "CommandVelocity").V = vel
            MV(a.Axis, "CommandPosition").V = pos.V
        Next
    End Sub

    Public Function Stats() As Dictionary(Of String, Object)
        Return New Dictionary(Of String, Object) From {
            {"controller", Name}, {"processor", Processor},
            {"scan_count", ScanCount}, {"last_scan_ms", Math.Round(LastScanMs, 2)},
            {"programs", Programs.Count}, {"rungs", _rungCount}, {"st_routines", _stCount},
            {"controller_tags", Tags.Count}, {"aoi_types", TypeDefs.Values.Where(Function(t) t.IsAoi).Select(Function(t) t.Name).ToList()},
            {"drive_models", _drives.Count}, {"axis_models", _axes.Count},
            {"not_emulated", Unsupported.ToDictionary(Function(k) k.Key, Function(k) CObj(k.Value))},
            {"runtime_errors", Errors.Count},
            {"runtime_error_list", Errors.Take(25).Select(Function(k) k.Key & ": " & k.Value).ToList()},
            {"load_warnings", LoadWarnings.Take(25).ToList()},
            {"tags_not_in_export", Undefined.Count},
            {"tags_not_in_export_sample", Undefined.Take(25).ToList()}
        }
    End Function
End Class

' ------------------------------------- ladder parser -----------------------------------------
Public Class RungParser
    Public Shared Function Parse(text As String) As List(Of RElem)
        Dim s = text.Trim()
        If s.EndsWith(";") Then s = s.Substring(0, s.Length - 1)
        Dim pos = 0
        Dim seq = ParseSeq(s, pos)
        SkipWs(s, pos)
        If pos < s.Length Then Throw New FormatException("unexpected '" & s(pos) & "' at " & pos.ToString())
        Return seq
    End Function

    Private Shared Sub SkipWs(s As String, ByRef pos As Integer)
        While pos < s.Length AndAlso Char.IsWhiteSpace(s(pos))
            pos += 1
        End While
    End Sub

    Private Shared Function ParseSeq(s As String, ByRef pos As Integer) As List(Of RElem)
        Dim seq As New List(Of RElem)
        While True
            SkipWs(s, pos)
            If pos >= s.Length Then Exit While
            Dim ch = s(pos)
            If ch = ","c OrElse ch = "]"c Then Exit While
            If ch = "["c Then
                pos += 1
                Dim br As New RElem With {.Legs = New List(Of List(Of RElem))}
                While True
                    br.Legs.Add(ParseSeq(s, pos))
                    SkipWs(s, pos)
                    If pos >= s.Length Then Throw New FormatException("unclosed branch")
                    If s(pos) = ","c Then
                        pos += 1
                        Continue While
                    End If
                    pos += 1   ' ]
                    Exit While
                End While
                seq.Add(br)
            ElseIf Lexer.IsIdStart(ch) Then
                Dim st = pos
                While pos < s.Length AndAlso Lexer.IsIdChar(s(pos))
                    pos += 1
                End While
                Dim e As New RElem With {.Name = s.Substring(st, pos - st)}
                SkipWs(s, pos)
                Dim args As New List(Of String)
                If pos < s.Length AndAlso s(pos) = "("c Then
                    pos += 1
                    Dim depth = 0
                    Dim a0 = pos
                    While pos < s.Length
                        Dim c2 = s(pos)
                        If c2 = "("c OrElse c2 = "["c Then depth += 1
                        If c2 = "]"c Then depth -= 1
                        If c2 = ")"c Then
                            If depth = 0 Then Exit While
                            depth -= 1
                        End If
                        If c2 = ","c AndAlso depth = 0 Then
                            args.Add(s.Substring(a0, pos - a0).Trim())
                            a0 = pos + 1
                        End If
                        pos += 1
                    End While
                    If pos >= s.Length Then Throw New FormatException("unclosed ( after " & e.Name)
                    Dim last = s.Substring(a0, pos - a0).Trim()
                    If args.Count > 0 OrElse last <> "" Then args.Add(last)
                    pos += 1
                End If
                e.Args = args.ToArray()
                e.X = New Expr(e.Args.Length) {}
                e.P = New CPath(e.Args.Length) {}
                seq.Add(e)
            Else
                Throw New FormatException("unexpected '" & ch & "' at " & pos.ToString())
            End If
        End While
        Return seq
    End Function

    Public Shared Function MakeCall(name As String, argText As String) As RElem
        Dim r = Parse(name & "(" & argText & ")")
        Return r(0)
    End Function
End Class

' ------------------------------------- structured text ---------------------------------------
Public MustInherit Class Stmt
    Public MustOverride Sub Run(em As Emu, c As Ctx)
    Public Shared Sub RunAll(body As List(Of Stmt), em As Emu, c As Ctx)
        For Each s In body
            s.Run(em, c)
            If c.Brk OrElse c.Ret Then Exit For
        Next
    End Sub
End Class

Public Class SAssign
    Inherits Stmt
    Public Target As CPath
    Public Value As Expr
    Public Overrides Sub Run(em As Emu, c As Ctx)
        Dim r = em.Resolve(Target, c)
        If r.N.K <> 0 AndAlso TypeOf Value Is EPath Then
            em.CopyNode(em.Resolve(DirectCast(Value, EPath).P, c).N, r.N)   ' structure := structure
        Else
            SetD(r, Value.Ev(em, c).D)
        End If
    End Sub
End Class

Public Class SIf
    Inherits Stmt
    Public Conds As New List(Of Expr)
    Public Bodies As New List(Of List(Of Stmt))
    Public ElseBody As List(Of Stmt)
    Public Overrides Sub Run(em As Emu, c As Ctx)
        For i = 0 To Conds.Count - 1
            If Conds(i).Ev(em, c).D <> 0 Then
                RunAll(Bodies(i), em, c)
                Return
            End If
        Next
        If ElseBody IsNot Nothing Then RunAll(ElseBody, em, c)
    End Sub
End Class

Public Class SCase
    Inherits Stmt
    Public Sel As Expr
    Public Lo As New List(Of List(Of Double))
    Public Hi As New List(Of List(Of Double))
    Public Bodies As New List(Of List(Of Stmt))
    Public ElseBody As List(Of Stmt)
    Public Overrides Sub Run(em As Emu, c As Ctx)
        Dim v = Sel.Ev(em, c).D
        For i = 0 To Bodies.Count - 1
            For k = 0 To Lo(i).Count - 1
                If v >= Lo(i)(k) AndAlso v <= Hi(i)(k) Then
                    RunAll(Bodies(i), em, c)
                    Return
                End If
            Next
        Next
        If ElseBody IsNot Nothing Then RunAll(ElseBody, em, c)
    End Sub
End Class

Public Class SLoop
    Inherits Stmt
    Public Kind As Integer           ' 0 FOR, 1 WHILE, 2 REPEAT
    Public Var As CPath
    Public From As Expr
    Public Lim As Expr
    Public By As Expr
    Public Cond As Expr
    Public Body As List(Of Stmt)
    Public Overrides Sub Run(em As Emu, c As Ctx)
        Dim guard = 0
        If Kind = 0 Then
            Dim r = em.Resolve(Var, c)
            Dim stepV = If(By Is Nothing, 1.0, By.Ev(em, c).D)
            If stepV = 0 Then Throw New InvalidOperationException("FOR ... BY 0")
            SetD(r, From.Ev(em, c).D)
            Dim lim = Me.Lim.Ev(em, c).D
            While If(stepV > 0, GetD(r) <= lim, GetD(r) >= lim)
                RunAll(Body, em, c)
                If c.Brk OrElse c.Ret Then Exit While
                r = em.Resolve(Var, c)
                SetD(r, GetD(r) + stepV)
                guard += 1
                If guard > 200000 Then Throw New InvalidOperationException("FOR loop ran 200000 times: stopped")
            End While
        ElseIf Kind = 1 Then
            While Cond.Ev(em, c).D <> 0
                RunAll(Body, em, c)
                If c.Brk OrElse c.Ret Then Exit While
                guard += 1
                If guard > 200000 Then Throw New InvalidOperationException("WHILE loop ran 200000 times: stopped")
            End While
        Else
            Do
                RunAll(Body, em, c)
                If c.Brk OrElse c.Ret Then Exit Do
                guard += 1
                If guard > 200000 Then Throw New InvalidOperationException("REPEAT loop ran 200000 times: stopped")
            Loop Until Cond.Ev(em, c).D <> 0
        End If
        c.Brk = False
    End Sub
End Class

Public Class SJump
    Inherits Stmt
    Public IsReturn As Boolean
    Public Overrides Sub Run(em As Emu, c As Ctx)
        If IsReturn Then c.Ret = True Else c.Brk = True
    End Sub
End Class

Public Class SCall
    Inherits Stmt
    Public E As RElem
    Public Overrides Sub Run(em As Emu, c As Ctx)
        em.Exec(E, True, c)
    End Sub
End Class

Public Class StParser
    Private ReadOnly _src As String
    Private ReadOnly _t As List(Of Tok)
    Private _p As Integer

    Private Sub New(src As String)
        _src = src
        _t = Lexer.Lex(src)
    End Sub

    Public Shared Function ParseAll(src As String) As List(Of Stmt)
        Dim p As New StParser(src)
        Dim body = p.Block()
        If p.Cur.Kind <> 0 Then Throw New FormatException("unexpected '" & p.Cur.Text & "' near: " & p.Near())
        Return body
    End Function

    Private ReadOnly Property Cur As Tok
        Get
            Return _t(_p)
        End Get
    End Property

    Private Function Near() As String
        Dim a = Math.Max(0, Cur.Pos - 30)
        Return _src.Substring(a, Math.Min(_src.Length - a, 70)).Replace(vbLf, " ").Trim()
    End Function

    Private Function IsKw(ParamArray k As String()) As Boolean
        Return Cur.Kind = 3 AndAlso k.Contains(Cur.Text)
    End Function
    Private Function IsSym(s As String) As Boolean
        Return Cur.Kind = 4 AndAlso Cur.Text = s
    End Function
    Private Sub Want(kind As Integer, text As String)
        If Cur.Kind <> kind OrElse Cur.Text <> text Then Throw New FormatException("expected " & text & " near: " & Near())
        _p += 1
    End Sub
    Private Function Ex() As Expr
        Dim ep As New ExprParser(_t, _p)
        Dim e = ep.ParseExpr()
        _p = ep.Pos
        Return e
    End Function
    Private Sub Semi()
        If IsSym(";") Then _p += 1
    End Sub

    ' Statements until a block-ending keyword (or a CASE label when inCase).
    Private Function Block(Optional inCase As Boolean = False) As List(Of Stmt)
        Dim body As New List(Of Stmt)
        While True
            Dim c = Cur
            If c.Kind = 0 Then Exit While
            If c.Kind = 3 AndAlso (c.Text.StartsWith("END_") OrElse c.Text = "ELSE" OrElse c.Text = "ELSIF" OrElse c.Text = "UNTIL") Then Exit While
            If inCase AndAlso (c.Kind = 1 OrElse (c.Kind = 4 AndAlso c.Text = "-")) Then Exit While
            If IsSym(";") Then
                _p += 1
                Continue While
            End If
            body.Add(Statement())
        End While
        Return body
    End Function

    Private Function Statement() As Stmt
        Dim c = Cur
        If c.Kind = 3 Then
            Select Case c.Text
                Case "IF"
                    _p += 1
                    Dim s As New SIf()
                    s.Conds.Add(Ex())
                    Want(3, "THEN")
                    s.Bodies.Add(Block())
                    While IsKw("ELSIF")
                        _p += 1
                        s.Conds.Add(Ex())
                        Want(3, "THEN")
                        s.Bodies.Add(Block())
                    End While
                    If IsKw("ELSE") Then
                        _p += 1
                        s.ElseBody = Block()
                    End If
                    Want(3, "END_IF")
                    Semi()
                    Return s
                Case "CASE"
                    _p += 1
                    Dim s As New SCase With {.Sel = Ex()}
                    Want(3, "OF")
                    While Not IsKw("END_CASE", "ELSE") AndAlso Cur.Kind <> 0
                        Dim lo As New List(Of Double), hi As New List(Of Double)
                        While True
                            Dim a = ConstNum()
                            Dim b2 = a
                            If IsSym("..") Then
                                _p += 1
                                b2 = ConstNum()
                            End If
                            lo.Add(a)
                            hi.Add(b2)
                            If IsSym(",") Then
                                _p += 1
                                Continue While
                            End If
                            Exit While
                        End While
                        Want(4, ":")
                        s.Lo.Add(lo)
                        s.Hi.Add(hi)
                        s.Bodies.Add(Block(True))
                    End While
                    If IsKw("ELSE") Then
                        _p += 1
                        s.ElseBody = Block()
                    End If
                    Want(3, "END_CASE")
                    Semi()
                    Return s
                Case "FOR"
                    _p += 1
                    Dim s As New SLoop With {.Kind = 0}
                    If Cur.Kind <> 2 Then Throw New FormatException("FOR needs a variable near: " & Near())
                    s.Var = CPath.Parse(Cur.Text)
                    _p += 1
                    Want(4, ":=")
                    s.From = Ex()
                    Want(3, "TO")
                    s.Lim = Ex()
                    If IsKw("BY") Then
                        _p += 1
                        s.By = Ex()
                    End If
                    Want(3, "DO")
                    s.Body = Block()
                    Want(3, "END_FOR")
                    Semi()
                    Return s
                Case "WHILE"
                    _p += 1
                    Dim s As New SLoop With {.Kind = 1, .Cond = Ex()}
                    Want(3, "DO")
                    s.Body = Block()
                    Want(3, "END_WHILE")
                    Semi()
                    Return s
                Case "REPEAT"
                    _p += 1
                    Dim s As New SLoop With {.Kind = 2, .Body = Block()}
                    Want(3, "UNTIL")
                    s.Cond = Ex()
                    Want(3, "END_REPEAT")
                    Semi()
                    Return s
                Case "EXIT", "RETURN"
                    _p += 1
                    Semi()
                    Return New SJump With {.IsReturn = (c.Text = "RETURN")}
            End Select
            Throw New FormatException("unexpected " & c.Text & " near: " & Near())
        End If
        If c.Kind = 2 Then
            _p += 1
            If IsSym("(") Then
                ' instruction or add-on instruction call: keep the raw operand text
                Dim open = Cur.Pos
                Dim depth = 0
                While Cur.Kind <> 0
                    If IsSym("(") Then depth += 1
                    If IsSym(")") Then
                        depth -= 1
                        If depth = 0 Then Exit While
                    End If
                    _p += 1
                End While
                If Cur.Kind = 0 Then Throw New FormatException("unclosed ( after " & c.Text)
                Dim raw = _src.Substring(open + 1, Cur.Pos - open - 1)
                _p += 1
                Semi()
                Return New SCall With {.E = RungParser.MakeCall(c.Text, StripComments(raw))}
            End If
            Want(4, ":=")
            Dim a As New SAssign With {.Target = CPath.Parse(c.Text), .Value = Ex()}
            Semi()
            Return a
        End If
        Throw New FormatException("unexpected '" & c.Text & "' near: " & Near())
    End Function

    Private Function ConstNum() As Double
        Dim neg = False
        If IsSym("-") Then
            neg = True
            _p += 1
        End If
        If Cur.Kind <> 1 Then Throw New FormatException("CASE label must be a number near: " & Near())
        Dim v = ParseNum(Cur.Text)
        _p += 1
        Return If(neg, -v, v)
    End Function

    Private Shared Function StripComments(s As String) As String
        Dim sb As New StringBuilder()
        For Each t In Lexer.Lex(s)
            If t.Kind <> 0 Then sb.Append(s, t.Pos, t.EndPos - t.Pos).Append(" "c)
        Next
        Return sb.ToString().Replace(" . ", ".").Trim()
    End Function
End Class
