Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Reflection
Imports System.Text.Json.Nodes
Imports System.Threading.Tasks

' PlcBridge.S5k - helper process that drives Studio 5000 through the Logix Designer SDK.
' Usage: PlcBridge.S5k.exe <op> <request.json> <result.json>
' Started by PlcBridge for the s5k_* tools; kept in its own process because SDK operations take minutes,
' and so that PlcBridge itself builds and runs on machines without the SDK.
'
' The SDK client is found and called by reflection, so nothing here is tied to one SDK version at compile
' time. "info" lists what the installed SDK really offers.
'
' Offline ops: info, export, partial_export, partial_import.
' Online ops: online_status and upload only read the controller. download and set_mode stop after a preflight,
' write <result.json>.preflight and wait for the line GO on standard input; since v2.11 PlcBridge sends it as soon as
' it has journaled the preflight (no permit, no approval). Anything else, or no answer, cancels. Online ops work on a temporary copy of the project.
' Nothing here touches safety signatures, safety lock or the SD card.
Module Program
    Private _sdk As Type
    Private _sdkAsm As Assembly
    Private _outFile As String

    Function Main(args As String()) As Integer
        If args.Length < 3 Then
            Console.Error.WriteLine("usage: PlcBridge.S5k <op> <request.json> <result.json>   ops: info | export | partial_export | partial_import | online_status | upload | download | set_mode")
            Return 2
        End If
        ' Rockwell's FtspAdapter.exe (32-bit, started by the SDK for online work) is built for .NET 8 x86, which is end of life
        ' and gets removed from PCs. Without it the adapter does not start and the SDK reports "An unknown error has occurred"
        ' (2026-12-04). Child processes inherit this, so the adapter runs on the newest installed x86 runtime. Left alone if already set.
        If String.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD")) Then
            Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "Major")
        End If
        Dim result As JsonObject
        Dim ok = True
        Dim t0 = DateTime.Now
        _outFile = args(2)
        Try
            Dim req = JsonNode.Parse(File.ReadAllText(args(1))).AsObject()
            result = RunOp(args(0).ToLowerInvariant(), req).GetAwaiter().GetResult()
        Catch ex As Exception
            Dim e = ex
            While (TypeOf e Is TargetInvocationException OrElse TypeOf e Is AggregateException) AndAlso e.InnerException IsNot Nothing
                e = e.InnerException
            End While
            result = New JsonObject From {{"error", e.GetType().Name & ": " & e.Message}}
            ok = False
        End Try
        result("ok") = ok
        result("seconds") = Math.Round((DateTime.Now - t0).TotalSeconds, 1)
        File.WriteAllText(args(2), result.ToJsonString())
        Return If(ok, 0, 1)
    End Function

    ' ---------------- SDK discovery ----------------
    Private Function Sdk() As Type
        If _sdk IsNot Nothing Then Return _sdk
        Dim files As New List(Of String)
        Dim forced = Environment.GetEnvironmentVariable("PLCBRIDGE_S5K_SDK_DLL")
        If Not String.IsNullOrEmpty(forced) Then
            files.Add(forced)
        Else
            files.AddRange(Directory.GetFiles(AppContext.BaseDirectory, "*.dll").Where(
                Function(f) Path.GetFileName(f).IndexOf("LogixDesigner", StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                            Path.GetFileName(f).StartsWith("RockwellAutomation", StringComparison.OrdinalIgnoreCase)))
        End If
        For Each f In files
            Try
                Dim asm = Assembly.LoadFrom(f)
                Dim t = asm.GetExportedTypes().FirstOrDefault(Function(x) x.Name = "LogixProject")
                If t IsNot Nothing Then
                    _sdk = t
                    _sdkAsm = asm
                    Return t
                End If
            Catch
            End Try
        Next
        Throw New InvalidOperationException("Logix Designer SDK client not found next to this program. Install the Logix Designer SDK, then rebuild PlcBridge.S5k so NuGet restores RockwellAutomation.LogixDesigner.CSClient.")
    End Function

    Private Function Sig(m As MethodInfo) As String
        Return If(m.IsStatic, "static ", "") & m.Name & "(" & String.Join(", ", m.GetParameters().Select(
            Function(p) p.ParameterType.Name & " " & p.Name & If(p.HasDefaultValue OrElse p.IsOptional, " = default", ""))) & ") -> " & PrettyReturn(m.ReturnType)
    End Function

    Private Function PrettyReturn(t As Type) As String
        If t.IsGenericType Then Return t.Name.Split("`"c)(0) & "<" & String.Join(",", t.GetGenericArguments().Select(Function(a) a.Name)) & ">"
        Return t.Name
    End Function

    ' ---------------- late-bound call ----------------
    Private Function ConvertArg(a As Object, pt As Type) As Object
        If a Is Nothing Then Return Nothing
        Dim u = If(Nullable.GetUnderlyingType(pt), pt)
        If u.IsInstanceOfType(a) Then Return a
        If u.IsEnum Then Return [Enum].Parse(u, a.ToString(), True)
        Return Convert.ChangeType(a, u, Globalization.CultureInfo.InvariantCulture)
    End Function

    Private Async Function CallAsync(target As Object, name As String, ParamArray args As Object()) As Task(Of Object)
        Dim t = Sdk()
        Dim flags = BindingFlags.Public Or If(target Is Nothing, BindingFlags.Static, BindingFlags.Instance)
        ' Trailing parameters we do not supply must be fillable: optional, a CancellationToken, or a reference type (passed as Nothing).
        Dim cands = t.GetMethods(flags).Where(Function(m) m.Name = name AndAlso m.GetParameters().Length >= args.Length AndAlso
            m.GetParameters().Skip(args.Length).All(Function(p) p.HasDefaultValue OrElse p.IsOptional OrElse Not p.ParameterType.IsValueType OrElse
                                                        p.ParameterType Is GetType(Threading.CancellationToken))).OrderBy(Function(m) m.GetParameters().Length).ToList()
        If cands.Count = 0 Then
            Dim near = t.GetMethods(BindingFlags.Public Or BindingFlags.Static Or BindingFlags.Instance).Where(Function(m) m.Name = name).Select(AddressOf Sig).ToList()
            Throw New MissingMethodException("the installed SDK has no " & name & " taking " & args.Length.ToString() & " argument(s)." &
                If(near.Count > 0, " It has: " & String.Join(" | ", near), " Run s5k_info to see what it offers."))
        End If
        Dim lastErr As Exception = Nothing
        For Each m In cands
            Dim ps = m.GetParameters()
            Dim conv(ps.Length - 1) As Object
            Try
                For i = 0 To ps.Length - 1
                    If i < args.Length Then
                        conv(i) = ConvertArg(args(i), ps(i).ParameterType)
                    ElseIf ps(i).HasDefaultValue Then
                        conv(i) = ps(i).DefaultValue
                    ElseIf ps(i).ParameterType.IsValueType Then
                        conv(i) = Activator.CreateInstance(ps(i).ParameterType)
                    Else
                        conv(i) = Nothing
                    End If
                Next
            Catch ex As Exception
                lastErr = ex
                Continue For
            End Try
            Dim r = m.Invoke(target, conv)
            If TypeOf r Is Task Then
                Dim tk = DirectCast(r, Task)
                Await tk
                Dim rp = tk.GetType().GetProperty("Result")
                If rp Is Nothing OrElse rp.PropertyType.Name = "VoidTaskResult" Then Return Nothing
                Return rp.GetValue(tk)
            End If
            Return r
        Next
        Throw New ArgumentException("could not convert arguments for " & name & ": " & If(lastErr Is Nothing, "", lastErr.Message))
    End Function

    ' The SDK's console logger when it has one, so its progress and error text reach the caller.
    Private Function SdkLogger() As Object
        Sdk()
        Try
            Dim lt = _sdkAsm.GetExportedTypes().FirstOrDefault(Function(x) x.Name = "StdOutEventLogger")
            If lt IsNot Nothing Then Return Activator.CreateInstance(lt)
        Catch
        End Try
        Return Nothing
    End Function

    Private Async Function OpenAsync(acd As String) As Task(Of Object)
        If Not File.Exists(acd) Then Throw New FileNotFoundException("project not found: " & acd)
        Dim logger = SdkLogger()
        Dim p = If(logger Is Nothing, Await CallAsync(Nothing, "OpenLogixProjectAsync", acd), Await CallAsync(Nothing, "OpenLogixProjectAsync", acd, logger))
        If p Is Nothing Then Throw New InvalidOperationException("OpenLogixProjectAsync returned nothing")
        Return p
    End Function

    Private Async Function CloseAsync(p As Object) As Task
        If p Is Nothing Then Return
        Try
            If TypeOf p Is IAsyncDisposable Then
                Await DirectCast(p, IAsyncDisposable).DisposeAsync()
            ElseIf TypeOf p Is IDisposable Then
                DirectCast(p, IDisposable).Dispose()
            End If
        Catch
        End Try
    End Function

    Private Function S(req As JsonObject, key As String, Optional required As Boolean = True) As String
        Dim v = req(key)
        Dim str = If(v Is Nothing, Nothing, v.ToString())
        If required AndAlso String.IsNullOrWhiteSpace(str) Then Throw New ArgumentException("'" & key & "' missing")
        Return str
    End Function

    ' The SDK wants XPaths without a leading slash: Controller/Programs/Program[@Name='P']/Routines/Routine[@Name='R']
    Private Function NormXPath(x As String) As String
        x = x.Trim()
        While x.StartsWith("/")
            x = x.Substring(1)
        End While
        If x.StartsWith("RSLogix5000Content/", StringComparison.OrdinalIgnoreCase) Then x = x.Substring("RSLogix5000Content/".Length)
        Return x
    End Function

    Private Function FileInfoObj(path As String) As JsonObject
        Dim fi As New FileInfo(path)
        Return New JsonObject From {{"path", fi.FullName}, {"bytes", fi.Length}, {"modified", fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")}}
    End Function

    ' ---------------- online helpers ----------------
    Private Function Unwrap(ex As Exception) As Exception
        While (TypeOf ex Is TargetInvocationException OrElse TypeOf ex Is AggregateException) AndAlso ex.InnerException IsNot Nothing
            ex = ex.InnerException
        End While
        Return ex
    End Function

    ' Online ops never open the caller's project: they open a throw-away copy.
    Private Function WorkCopy(acd As String) As String
        If Not File.Exists(acd) Then Throw New FileNotFoundException("project not found: " & acd)
        Dim c = Path.Combine(Environment.CurrentDirectory, "online_" & Guid.NewGuid().ToString("N").Substring(0, 10) & ".ACD")
        File.Copy(acd, c)
        Return c
    End Function

    Private Sub DropCopy(c As String)
        If c Is Nothing Then Return
        Try
            For Each f In Directory.GetFiles(Path.GetDirectoryName(c), Path.GetFileNameWithoutExtension(c) & "*")
                Try
                    File.Delete(f)
                Catch
                End Try
            Next
        Catch
        End Try
    End Sub

    ' Sets the path if one was given, then reads the path in use and the controller mode.
    Private Async Function PreflightAsync(p As Object, req As JsonObject) As Task(Of JsonObject)
        Dim cp = S(req, "comm_path", False)
        If Not String.IsNullOrWhiteSpace(cp) Then Await CallAsync(p, "SetCommunicationsPathAsync", cp)
        Dim used = CStr(Await CallAsync(p, "GetCommunicationsPathAsync"))
        If String.IsNullOrWhiteSpace(used) Then Throw New InvalidOperationException("the project has no communications path: pass comm_path (as shown in Studio 5000, e.g. AB_ETHIP-1\192.168.1.10)")
        Dim mode = (Await CallAsync(p, "ReadControllerModeAsync")).ToString()
        Return New JsonObject From {{"comm_path", used}, {"controller_mode", mode}}
    End Function

    ' Hands the preflight to PlcBridge and blocks until it answers on standard input. Only the line GO continues.
    Private Sub WaitForGo(preflight As JsonObject)
        Dim tmp = _outFile & ".preflight.tmp"
        File.WriteAllText(tmp, preflight.ToJsonString())
        File.Move(tmp, _outFile & ".preflight", True)
        Dim rd = Task.Run(Function() Console.In.ReadLine())
        If Not rd.Wait(TimeSpan.FromSeconds(300)) Then Throw New OperationCanceledException("cancelled: no GO from PlcBridge")
        Dim line = If(rd.Result, "").Trim()
        If line <> "GO" Then Throw New OperationCanceledException("cancelled" & If(line.StartsWith("NO ") AndAlso line.Length > 3, ": " & line.Substring(3), If(line = "", ": no answer", "")))
    End Sub

    ' ---------------- operations ----------------
    Private Async Function RunOp(op As String, req As JsonObject) As Task(Of JsonObject)
        Select Case op
            Case "info"
                Dim t = Sdk()
                Dim methods As New JsonArray()
                For Each m In t.GetMethods(BindingFlags.Public Or BindingFlags.Static Or BindingFlags.Instance Or BindingFlags.DeclaredOnly).
                        Where(Function(x) Not x.IsSpecialName).OrderBy(Function(x) x.Name)
                    methods.Add(Sig(m))
                Next
                Dim enums As New JsonObject()
                For Each et In _sdkAsm.GetExportedTypes().Where(Function(x) x.IsEnum)
                    Dim names As New JsonArray()
                    For Each n In [Enum].GetNames(et)
                        names.Add(n)
                    Next
                    enums(et.FullName.Replace("+", ".")) = names
                Next
                Return New JsonObject From {
                    {"sdk_assembly", _sdkAsm.GetName().Name}, {"sdk_version", _sdkAsm.GetName().Version.ToString()}, {"sdk_file", _sdkAsm.Location},
                    {"class", t.FullName}, {"methods", methods}, {"enums", enums},
                    {"helper_ops", "offline: info, export, partial_export, partial_import. online: online_status, upload (read only), download, set_mode"}}

            Case "export"
                Dim acd = S(req, "acd"), outFile = S(req, "out")
                Dim overwrite = (S(req, "overwrite", False) = "true")
                If File.Exists(outFile) AndAlso Not overwrite Then Throw New IOException("output exists (pass overwrite): " & outFile)
                Dim p = Await OpenAsync(acd)
                Try
                    Await CallAsync(p, "SaveAsAsync", outFile, True)
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                End Try
                If Not File.Exists(outFile) Then Throw New IOException("the SDK reported success but did not write " & outFile)
                Return New JsonObject From {{"source", FileInfoObj(acd)}, {"written", FileInfoObj(outFile)}}

            Case "partial_export"
                Dim acd = S(req, "acd"), outFile = S(req, "out"), xp = NormXPath(S(req, "xpath"))
                Dim overwrite = (S(req, "overwrite", False) = "true")
                If File.Exists(outFile) AndAlso Not overwrite Then Throw New IOException("output exists (pass overwrite): " & outFile)
                If File.Exists(outFile) Then File.Delete(outFile)   ' the SDK refuses to export over an existing file
                Dim p = Await OpenAsync(acd)
                Try
                    Await CallAsync(p, "PartialExportToXmlFileAsync", xp, outFile)
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                End Try
                If Not File.Exists(outFile) Then Throw New IOException("the SDK reported success but did not write " & outFile)
                Return New JsonObject From {{"xpath", xp}, {"written", FileInfoObj(outFile)}}

            Case "partial_import"
                ' Never edits the source project: works on a copy saved under a new name.
                Dim acd = S(req, "acd"), saveAs = S(req, "save_as"), xp = NormXPath(S(req, "xpath")), imp = S(req, "file")
                Dim coll = If(S(req, "collision", False), "OverwriteOnColl")
                If Not File.Exists(imp) Then Throw New FileNotFoundException("import file not found: " & imp)
                If Path.GetFullPath(acd).Equals(Path.GetFullPath(saveAs), StringComparison.OrdinalIgnoreCase) Then Throw New ArgumentException("save_as must be a different file from acd")
                If File.Exists(saveAs) Then Throw New IOException("save_as already exists: " & saveAs)
                File.Copy(acd, saveAs)
                Dim p As Object = Nothing
                Try
                    p = Await OpenAsync(saveAs)
                    Await CallAsync(p, "PartialImportFromXmlFileAsync", xp, imp, coll)
                    Await CallAsync(p, "SaveAsync")
                Catch
                    CloseAsync(p).GetAwaiter().GetResult()
                    p = Nothing
                    Try
                        File.Delete(saveAs)   ' do not leave a half-imported copy that looks finished
                    Catch
                    End Try
                    Throw
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                End Try
                Return New JsonObject From {{"source_untouched", FileInfoObj(acd)}, {"imported", imp}, {"xpath", xp}, {"collision", coll}, {"written", FileInfoObj(saveAs)}}

            Case "online_status"
                Dim acd = S(req, "acd")
                Dim copy = WorkCopy(acd)
                Dim p As Object = Nothing
                Try
                    p = Await OpenAsync(copy)
                    Dim r = Await PreflightAsync(p, req)
                    r("connected_state") = (Await CallAsync(p, "ReadConnectedStateAsync")).ToString()
                    If S(req, "go_online", False) <> "false" Then
                        ' Going online needs the project to match what is in the controller. A mismatch is reported, not fatal.
                        Try
                            Await CallAsync(p, "GoOnlineAsync")
                            r("went_online") = True
                            r("connected_state") = (Await CallAsync(p, "ReadConnectedStateAsync")).ToString()
                            Await CallAsync(p, "GoOfflineAsync")
                        Catch ex As Exception
                            r("went_online") = False
                            r("go_online_error") = Unwrap(ex).Message
                        End Try
                    End If
                    r("project") = FileInfoObj(acd)
                    Return r
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                    DropCopy(copy)
                End Try

            Case "upload"
                Dim cp = S(req, "comm_path"), saveAs = S(req, "save_as")
                If File.Exists(saveAs) Then Throw New IOException("save_as already exists: " & saveAs)
                Dim logger = SdkLogger()
                Dim p = If(logger Is Nothing, Await CallAsync(Nothing, "UploadToNewProjectAsync", saveAs, cp), Await CallAsync(Nothing, "UploadToNewProjectAsync", saveAs, cp, logger))
                Try
                    If Not File.Exists(saveAs) AndAlso p IsNot Nothing Then Await CallAsync(p, "SaveAsync")
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                End Try
                If Not File.Exists(saveAs) Then Throw New IOException("the SDK reported success but did not write " & saveAs)
                Return New JsonObject From {{"comm_path", cp}, {"written", FileInfoObj(saveAs)}}

            Case "download"
                Dim acd = S(req, "acd")
                Dim stopFirst = (S(req, "stop_controller", False) = "true")
                Dim copy = WorkCopy(acd)
                Dim p As Object = Nothing
                Try
                    p = Await OpenAsync(copy)
                    Dim pf = Await PreflightAsync(p, req)
                    Dim before = pf("controller_mode").ToString()
                    If before <> "Program" AndAlso Not stopFirst Then Throw New InvalidOperationException("the controller is in " & before & " mode. A download needs Program mode: put it in Program first, or pass stop_controller.")
                    pf("op") = "download"
                    pf("project") = FileInfoObj(acd)
                    pf("will_stop_controller") = (before <> "Program")
                    WaitForGo(pf)
                    ' Look at the mode again before acting.
                    Dim now = (Await CallAsync(p, "ReadControllerModeAsync")).ToString()
                    If now <> "Program" Then
                        If Not stopFirst Then Throw New InvalidOperationException("the controller went to " & now & " mode after the preflight; nothing was downloaded")
                        Await CallAsync(p, "ChangeControllerModeAsync", "Program")
                    End If
                    Await CallAsync(p, "DownloadAsync")
                    Dim after = (Await CallAsync(p, "ReadControllerModeAsync")).ToString()
                    Return New JsonObject From {{"downloaded", FileInfoObj(acd)}, {"comm_path", pf("comm_path").ToString()}, {"mode_before", before}, {"mode_after", after},
                                                {"note", "The controller is left as the download left it. Use set_mode to return it to Run."}}
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                    DropCopy(copy)
                End Try

            Case "set_mode"
                Dim acd = S(req, "acd"), want = S(req, "mode")
                Dim copy = WorkCopy(acd)
                Dim p As Object = Nothing
                Try
                    p = Await OpenAsync(copy)
                    Dim pf = Await PreflightAsync(p, req)
                    Dim before = pf("controller_mode").ToString()
                    If before.Equals(want, StringComparison.OrdinalIgnoreCase) Then
                        Return New JsonObject From {{"comm_path", pf("comm_path").ToString()}, {"mode_before", before}, {"mode_after", before}, {"changed", False}}
                    End If
                    pf("op") = "set_mode"
                    pf("requested_mode") = want
                    WaitForGo(pf)
                    Await CallAsync(p, "ChangeControllerModeAsync", want)
                    Dim after = (Await CallAsync(p, "ReadControllerModeAsync")).ToString()
                    Return New JsonObject From {{"comm_path", pf("comm_path").ToString()}, {"mode_before", before}, {"mode_after", after}, {"changed", True}}
                Finally
                    CloseAsync(p).GetAwaiter().GetResult()
                    DropCopy(copy)
                End Try
        End Select
        Throw New ArgumentException("unknown op '" & op & "' (info | export | partial_export | partial_import | online_status | upload | download | set_mode)")
    End Function
End Module
