Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Text.Json
Imports System.Threading

' PLC emulator, part 3: presents the emulated controller to the bridge core through the same
' interface as a real PLC, and runs the scan loop on its own thread.
Public Class EmuPlc
    Implements IPlcClient

    Private ReadOnly _em As New Emu()
    Private ReadOnly _file As String
    Private ReadOnly _scanMs As Integer
    Private _run As Boolean = True
    Private _scanError As String = ""

    Public Sub New(l5x As String, scanMs As Integer, models As Boolean)
        If String.IsNullOrWhiteSpace(l5x) OrElse Not File.Exists(l5x) Then Throw New FileNotFoundException("emulator.l5x not found: " & l5x)
        _file = l5x
        _scanMs = Math.Max(1, scanMs)
        _em.DriveModels = models
        _em.Load(l5x)
        Dim t As New Thread(AddressOf ScanLoop) With {.IsBackground = True, .Name = "emu-scan"}
        t.Start()
    End Sub

    Public Function Describe() As String
        Return _em.Name & " (" & _em.Processor & ") from " & Path.GetFileName(_file)
    End Function

    Private Sub ScanLoop()
        Dim sw = System.Diagnostics.Stopwatch.StartNew()
        While _run
            Dim t0 = sw.ElapsedMilliseconds
            SyncLock _em.L
                Try
                    _em.Scan()
                Catch ex As Exception
                    _scanError = ex.Message
                End Try
            End SyncLock
            Dim spent = CInt(sw.ElapsedMilliseconds - t0)
            Thread.Sleep(Math.Max(1, _scanMs - spent))
        End While
    End Sub

    Public Function Stats() As Dictionary(Of String, Object)
        SyncLock _em.L
            Dim s = _em.Stats()
            s("l5x") = _file
            s("scan_interval_ms") = _scanMs
            If _scanError <> "" Then s("scan_loop_error") = _scanError
            Return s
        End SyncLock
    End Function

    Public Sub SetModuleOnline(name As String, online As Boolean)
        SyncLock _em.L
            If Not _em.Modules.ContainsKey(name) Then Throw New KeyNotFoundException("no module '" & name & "' (" & String.Join(", ", _em.Modules.Keys) & ")")
            If online Then _em.ModuleOffline.Remove(name) Else _em.ModuleOffline.Add(name)
        End SyncLock
    End Sub

    ' ---- value rendering ----
    Private Shared Function Render(r As Ref) As Object
        If r.Bit >= 0 Then Return GetD(r) <> 0
        Dim n = r.N
        If n.K = 0 Then
            Select Case n.T
                Case "BOOL", "BIT" : Return n.V <> 0
                Case "REAL", "LREAL" : Return n.V
                Case "DYN" : Return If(n.V = Math.Truncate(n.V) AndAlso Math.Abs(n.V) < 9.0E+15, CObj(CLng(n.V)), CObj(n.V))
            End Select
            Return CLng(n.V)
        End If
        Return ToObj(n, 0)
    End Function

    Private Shared Function ToObj(n As Node, depth As Integer) As Object
        If n.K = 0 Then Return Render(New Ref With {.N = n, .Bit = -1})
        If depth > 6 Then Return "..."
        If n.K = 1 Then
            If Emu.IsString(n) Then Return Emu.GetString(n)
            Dim d As New Dictionary(Of String, Object)
            For Each kv In n.M
                d(kv.Key) = ToObj(kv.Value, depth + 1)
            Next
            Return d
        End If
        Dim l As New List(Of Object)
        For i = 0 To Math.Min(n.E.Count, 256) - 1
            l.Add(ToObj(n.E(i), depth + 1))
        Next
        If n.E.Count > 256 Then l.Add("... " & (n.E.Count - 256).ToString() & " more")
        Return l
    End Function

    Private Function Find(name As String) As Ref
        Try
            Dim p = CPath.Parse(name)
            ' a read must not invent tags: only resolve what exists
            Dim baseName = p.Steps(0).Name
            If Not baseName.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) AndAlso Not _em.Tags.ContainsKey(baseName) AndAlso Not _em.Aliases.ContainsKey(baseName) Then
                Throw New KeyNotFoundException("no tag '" & baseName & "'")
            End If
            Return _em.Resolve(p, Nothing)
        Catch ex As KeyNotFoundException
            Throw New ArgumentException("ErrorNotFound: " & ex.Message)
        End Try
    End Function

    Public Function Read(name As String, type As String, count As Integer) As Object Implements IPlcClient.Read
        SyncLock _em.L
            Dim r = Find(name)
            If count > 1 Then
                Dim arr = If(r.Arr, If(r.N.K = 2, r.N, Nothing))
                If arr Is Nothing Then Throw New ArgumentException("'" & name & "' is not an array element; count must be 1")
                Dim start = If(r.Arr Is Nothing, 0, r.Idx)
                Dim l As New List(Of Object)
                For i = start To Math.Min(arr.E.Count, start + count) - 1
                    l.Add(ToObj(arr.E(i), 0))
                Next
                Return l
            End If
            If type = "bool" AndAlso r.N.K = 0 Then Return GetD(r) <> 0
            Return Render(r)
        End SyncLock
    End Function

    Public Function ReadBool(name As String) As Boolean Implements IPlcClient.ReadBool
        SyncLock _em.L
            Return GetD(Find(name)) <> 0
        End SyncLock
    End Function

    Public Sub WriteDint(name As String, value As Integer) Implements IPlcClient.WriteDint
        SyncLock _em.L
            SetD(Find(name), value)
        End SyncLock
    End Sub

    Private Shared Function ToD(v As JsonElement) As Double
        Select Case v.ValueKind
            Case JsonValueKind.True : Return 1
            Case JsonValueKind.False : Return 0
            Case JsonValueKind.Number : Return v.GetDouble()
            Case JsonValueKind.String
                Dim s = v.GetString().Trim()
                If s.Equals("true", StringComparison.OrdinalIgnoreCase) OrElse s.Equals("on", StringComparison.OrdinalIgnoreCase) Then Return 1
                If s.Equals("false", StringComparison.OrdinalIgnoreCase) OrElse s.Equals("off", StringComparison.OrdinalIgnoreCase) Then Return 0
                Return ParseNum(s)
        End Select
        Throw New ArgumentException("not a number: " & v.GetRawText())
    End Function

    Public Function Write(name As String, type As String, value As JsonElement, ByRef oldValue As Object) As Object Implements IPlcClient.Write
        SyncLock _em.L
            ' sim_set (type Nothing) may create module tags the export does not define; a gated write may not
            Dim r = If(type Is Nothing, _em.ResolveText(name), Find(name))
            If value.ValueKind = JsonValueKind.Array Then
                Dim arr = If(r.Arr, If(r.N.K = 2, r.N, Nothing))
                If arr Is Nothing Then Throw New ArgumentException("'" & name & "' is not an array")
                Dim start = If(r.Arr Is Nothing, 0, r.Idx)
                Dim n = value.GetArrayLength()
                If start + n > arr.E.Count Then Throw New ArgumentException("array write runs past the end of " & name)
                Dim olds As New List(Of Object), news As New List(Of Object)
                Dim i = 0
                For Each e In value.EnumerateArray()
                    Dim el = arr.E(start + i)
                    If el.K <> 0 Then Throw New ArgumentException("structure elements - write their members")
                    olds.Add(ToObj(el, 0))
                    el.V = Coerce(el.T, ToD(e))
                    news.Add(ToObj(el, 0))
                    i += 1
                Next
                oldValue = olds
                Return news
            End If
            If r.N.K <> 0 Then
                If Emu.IsString(r.N) AndAlso value.ValueKind = JsonValueKind.String Then
                    oldValue = Emu.GetString(r.N)
                    Emu.SetString(r.N, value.GetString())
                    Return Emu.GetString(r.N)
                End If
                Throw New ArgumentException("structure - write its members")
            End If
            oldValue = Render(r)
            SetD(r, ToD(value))
            Return Render(r)
        End SyncLock
    End Function

    Private Shared Function KindName(n As Node) As String
        If n.K = 0 Then Return If(n.T = "DYN", "untyped", n.T.ToLowerInvariant())
        If n.K = 2 Then Return If(n.ET = "DYN", "untyped", If(IsAtomic(n.ET), n.ET.ToLowerInvariant(), n.ET))
        If Emu.IsString(n) Then Return "string"
        Return If(n.T = "DYN", "module", n.T)
    End Function

    Private Shared Function Info(name As String, n As Node) As TagInfoRec
        Return New TagInfoRec With {.Name = name, .Kind = KindName(n), .Dims = If(n.K = 2, If(n.Dims Is Nothing, n.E.Count.ToString(), String.Join(",", n.Dims)), "")}
    End Function

    Public Function Browse(Optional refresh As Boolean = False) As List(Of TagInfoRec) Implements IPlcClient.Browse
        SyncLock _em.L
            Dim res As New List(Of TagInfoRec)
            For Each kv In _em.Tags
                res.Add(Info(kv.Key, kv.Value))
            Next
            For Each kv In _em.Aliases
                Try
                    Dim r = _em.Resolve(kv.Value, Nothing)
                    res.Add(New TagInfoRec With {.Name = kv.Key, .Kind = If(r.Bit >= 0, "bool", KindName(r.N)), .Dims = ""})
                Catch
                End Try
            Next
            For Each pg In _em.Programs.Values
                For Each kv In pg.Tags
                    res.Add(Info("Program:" & pg.Name & "." & kv.Key, kv.Value))
                Next
            Next
            Return res
        End SyncLock
    End Function

    ' The emulator knows every member's type, so an explicit type is never needed (it is accepted and ignored,
    ' except "bool", which reads an integer as true/false).
    Public Function ResolveType(name As String, explicitType As String) As String Implements IPlcClient.ResolveType
        SyncLock _em.L
            Dim r = Find(name)
            If r.Bit >= 0 Then Return "bool"
            Dim n = r.N
            If n.K = 2 Then Return If(IsAtomic(n.ET) AndAlso n.ET <> "DYN", n.ET.ToLowerInvariant(), "struct")
            If n.K = 1 Then Return If(Emu.IsString(n), "string", "struct")
            Select Case n.T
                Case "BOOL", "BIT" : Return "bool"
                Case "DYN" : Return If(String.IsNullOrWhiteSpace(explicitType), "untyped", explicitType.Trim().ToLowerInvariant())
            End Select
            Return n.T.ToLowerInvariant()
        End SyncLock
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        _run = False
    End Sub
End Class
