Option Strict Off
Option Infer On

Imports System.Drawing
Imports System.Text.Json.Nodes
Imports System.Windows.Forms

' --selftest: the window checks itself the way a person would use it, and writes what it found.
' Runs on its own thread and reaches the controls through Invoke, so the window stays live while it waits.
Partial Public Class MainForm
    Public SelfTestDir As String = Nothing
    Public SelfTestTag As String = Nothing
    Public SelfTestValue As String = Nothing
    Private ReadOnly _st As New List(Of String)
    Private _stFails As Integer = 0

    Private Sub StartSelfTest()
        Dim th As New Threading.Thread(AddressOf SelfTestRun) With {.IsBackground = True}
        th.Start()
    End Sub

    Private Sub Chk(ok As Boolean, name As String, Optional detail As String = "")
        If Not ok Then _stFails += 1
        _st.Add(If(ok, "PASS", "FAIL") & "  " & name & If(String.IsNullOrEmpty(detail), "", "  [" & detail & "]"))
    End Sub

    Private Sub OnUi(a As Action)
        Invoke(a)
    End Sub

    Private Sub Snap(target As Control, file As String)
        OnUi(Sub()
                 Try
                     Using bmp As New Bitmap(target.Width, target.Height)
                         target.DrawToBitmap(bmp, New Rectangle(0, 0, target.Width, target.Height))
                         bmp.Save(IO.Path.Combine(SelfTestDir, file), Imaging.ImageFormat.Png)
                     End Using
                 Catch ex As Exception
                     _st.Add("NOTE  picture " & file & " not saved: " & ex.Message)
                 End Try
             End Sub)
    End Sub

    Private Function LabelText(name As String) As String
        Dim t As String = ""
        OnUi(Sub() t = _val(name).Text)
        Return t
    End Function

    Private Function ReadValue(tag As String) As String
        Dim r = _b.Execute("read", New JsonObject From {{"tags", New JsonArray(JsonValue.Create(tag))}}, _b.NewId("s"), "selftest")
        Return _b.ToJson(G(r, "values"))
    End Function

    ' Stands in for the person arming at the machine. Emulator only.
    Private Sub ArmInEmulator()
        _b.Execute("sim_set", New JsonObject From {{"sets", New JsonArray(New JsonObject From {{"name", "LLM_Enable"}, {"value", True}})}}, _b.NewId("s"), "selftest")
    End Sub

    ' Shows the approval dialog through the same path a download uses, and answers it from another thread.
    Private Function AskAndAnswer(word As String, approve As Boolean, picture As String) As Approval.Outcome
        Dim helper As New Threading.Thread(
            Sub()
                Threading.Thread.Sleep(2000)
                Dim dlg As ApprovalForm = Nothing
                OnUi(Sub()
                         For Each f As Form In Application.OpenForms
                             If TypeOf f Is ApprovalForm Then dlg = DirectCast(f, ApprovalForm)
                         Next
                     End Sub)
                If dlg Is Nothing Then Return
                If picture IsNot Nothing Then Snap(dlg, picture)
                If word IsNot Nothing Then OnUi(Sub() dlg.SelfTestAnswer(word, approve))
            End Sub) With {.IsBackground = True}
        helper.Start()
        Return Approval.Ask("PlcBridge: approve download? (SELF-TEST)",
                            "PlcBridge was asked to DOWNLOAD a project to a controller." & vbCrLf & vbCrLf &
                            "Target:    AB_ETHIP-1\192.168.1.10" & vbCrLf & "Project:   SELFTEST_ONLY.ACD" & vbCrLf &
                            "Mode now:  Run" & vbCrLf & "Permit:    NONE FROM THE MACHINE." & vbCrLf & vbCrLf &
                            "THIS IS THE WINDOW'S SELF-TEST. Nothing happens whatever is answered.", "192.168.1.10", 10)
    End Function

    Private Sub SelfTestRun()
        Try
            IO.Directory.CreateDirectory(SelfTestDir)
            Threading.Thread.Sleep(4000)

            ' 1. every tab draws
            Dim n = 0
            OnUi(Sub() n = _tabs.TabPages.Count)
            For i = 0 To n - 1
                Dim idx = i
                Dim title = ""
                OnUi(Sub()
                         _tabs.SelectedIndex = idx
                         title = _tabs.TabPages(idx).Text
                     End Sub)
                Threading.Thread.Sleep(600)
                Snap(Me, "tab" & i.ToString() & ".png")
                _st.Add("NOTE  tab " & i.ToString() & ": " & title)
            Next
            Chk(n = 6, "six tabs", n.ToString())
            Dim bandNow = ""
            Dim pickCount = 0
            Dim pickSel = ""
            OnUi(Sub()
                     bandNow = _bandText.Text
                     pickCount = _pick.Items.Count
                     If _pick.SelectedItem IsNot Nothing Then pickSel = DirectCast(_pick.SelectedItem, PickItem).File
                 End Sub)
            Chk(bandNow.StartsWith(If(_b.IsEmulator, "EMULATOR", "REAL PLC")), "band: says which target this window is on", bandNow)
            Chk(pickCount >= 1 AndAlso String.Equals(pickSel, _cfgPath, StringComparison.OrdinalIgnoreCase), "picker: lists the projects, this one selected", pickCount.ToString() & " project(s)")
            Chk(LabelText("PLC link") = "answering", "status: PLC link answering", LabelText("PLC link"))
            Chk(LabelText("Lease").StartsWith("none"), "status: no lease at start", LabelText("Lease"))

            ' 2. journal note typed in the window
            Dim noteText = "self-test note " & DateTime.Now.ToString("HH:mm:ss")
            OnUi(Sub()
                     _tabs.SelectedIndex = 2
                     _note.Text = noteText
                     AddNote()
                 End Sub)
            Threading.Thread.Sleep(4500)
            Dim found = False
            OnUi(Sub()
                     For Each it As ListViewItem In _lvJournal.Items
                         If it.SubItems(3).Text = noteText Then found = True
                     Next
                 End Sub)
            Chk(found, "journal: Add note shows in the list")
            Snap(Me, "journal.png")

            ' 3. write, see it in Writes (undo), revert it
            If _b.IsEmulator AndAlso SelfTestTag IsNot Nothing Then
                Dim before = ReadValue(SelfTestTag)
                Dim l = _b.Execute("lease_acquire", New JsonObject From {{"holder", "self-test"}, {"ttl_s", 30}}, _b.NewId("s"), "selftest")
                Chk(CBool(l("ok")), "write: lease taken", CStr(G(l, "error")))
                Threading.Thread.Sleep(800)     ' heartbeat running first, then arm, as at the machine
                ArmInEmulator()
                Threading.Thread.Sleep(1000)
                Dim w = _b.Execute("write", New JsonObject From {{"lease", CStr(G(l, "lease"))},
                                   {"writes", New JsonArray(New JsonObject From {{"name", SelfTestTag}, {"value", JsonNode.Parse(SelfTestValue)}})}}, _b.NewId("s"), "selftest")
                Chk(CBool(w("ok")), "write: " & SelfTestTag & " = " & SelfTestValue, CStr(G(w, "error")))
                Dim during = ReadValue(SelfTestTag)
                Chk(during <> before, "write: the value changed", before & " -> " & during)
                _b.Execute("lease_release", New JsonObject From {{"lease", CStr(G(l, "lease"))}}, _b.NewId("s"), "selftest")
                OnUi(Sub() _tabs.SelectedIndex = 1)
                Threading.Thread.Sleep(2500)
                Dim rows = 0
                Dim reqId As String = Nothing
                Dim canRevert = False
                OnUi(Sub()
                         rows = _lvWrites.Items.Count
                         If rows > 0 Then reqId = CStr(_lvWrites.Items(0).Tag)
                         canRevert = _btnRevertSel.Enabled AndAlso _btnRevertAll.Enabled
                     End Sub)
                Chk(rows >= 1 AndAlso canRevert, "writes tab: the write is listed and the Revert buttons are live", rows.ToString() & " row(s)")
                Snap(Me, "writes.png")
                Dim armLater As New Threading.Thread(Sub()
                                                         Threading.Thread.Sleep(700)
                                                         ArmInEmulator()
                                                     End Sub) With {.IsBackground = True}
                armLater.Start()
                Dim msg = RevertCore(reqId, "write request " & reqId)
                Chk(msg.StartsWith("Reverted"), "revert: the window's revert", msg)
                Dim after = ReadValue(SelfTestTag)
                Chk(after = before, "revert: the value is back", after)
                Threading.Thread.Sleep(2500)
                Dim rowsAfter = -1
                OnUi(Sub() rowsAfter = _lvWrites.Items.Count)
                Chk(rowsAfter = rows - 1, "writes tab: the reverted write left the list", rowsAfter.ToString() & " row(s)")
                Dim act = 0
                OnUi(Sub() act = _lvAct.Items.Count)
                Chk(act >= 4, "activity tab: the calls are listed", act.ToString() & " row(s)")
                OnUi(Sub() _tabs.SelectedIndex = 0)
                Threading.Thread.Sleep(500)
                Snap(Me, "activity.png")
            Else
                _st.Add("SKIP  write + revert (needs the emulator and --selftest-write <tag> <value>)")
            End If

            ' 4. drop lease
            Dim l2 = _b.Execute("lease_acquire", New JsonObject From {{"holder", "self-test agent"}, {"ttl_s", 60}}, _b.NewId("s"), "selftest")
            Threading.Thread.Sleep(2500)
            Dim dropEnabled = False
            OnUi(Sub() dropEnabled = _btnDrop.Enabled)
            Chk(CBool(l2("ok")) AndAlso LabelText("Lease").StartsWith("self-test agent") AndAlso dropEnabled, "lease: shown in the window, Drop lease live", LabelText("Lease"))
            Chk(LabelText("Heartbeat").StartsWith("running"), "heartbeat: running while the lease is held", LabelText("Heartbeat"))
            Snap(Me, "lease.png")
            _b.DropLease("self-test, as the Drop lease button does")
            Threading.Thread.Sleep(2500)
            Chk(LabelText("Lease").StartsWith("none"), "lease: dropped", LabelText("Lease"))
            Dim l3 = _b.Execute("lease_renew", New JsonObject From {{"lease", CStr(G(l2, "lease"))}}, _b.NewId("s"), "selftest")
            Chk(Not CBool(l3("ok")), "lease: the old holder cannot renew after the drop")

            ' 5. approval dialog, three ways
            Dim o1 = AskAndAnswer("192.168.1.10", True, "approval.png")
            Chk(o1.Approved AndAlso o1.Method = "typed", "approval: right address typed + Approve = yes", o1.Method & " / " & o1.Detail)
            Dim o2 = AskAndAnswer("192.168.1.11", True, Nothing)
            Chk(Not o2.Approved, "approval: wrong address typed = no", o2.Detail)
            Dim o3 = AskAndAnswer("192.168.1.10", False, Nothing)
            Chk(Not o3.Approved, "approval: Refuse = no", o3.Detail)
            Dim sw = System.Diagnostics.Stopwatch.StartNew()
            Dim o4 = AskAndAnswer(Nothing, False, Nothing)
            Chk(Not o4.Approved AndAlso sw.ElapsedMilliseconds > 8000, "approval: nobody answers = no after the time-out", o4.Detail & ", " & (sw.ElapsedMilliseconds \ 1000).ToString() & " s")

            ' 6. tray
            Dim hidden = False
            Dim trayOn = False
            Dim menuItems = 0
            OnUi(Sub() WindowState = FormWindowState.Minimized)
            Threading.Thread.Sleep(800)
            OnUi(Sub()
                     hidden = Not Visible
                     trayOn = _tray.Visible
                     menuItems = _tray.ContextMenuStrip.Items.Count
                 End Sub)
            Chk(hidden AndAlso trayOn AndAlso menuItems = 3, "tray: minimize hides the window, tray icon and its menu are there")
            OnUi(Sub() RestoreFromTray())
            Threading.Thread.Sleep(800)
            Dim back = False
            OnUi(Sub() back = Visible AndAlso WindowState = FormWindowState.Normal)
            Chk(back, "tray: Open brings the window back")

            ' 7. gate generator
            If SnapshotL5x IsNot Nothing Then
                Dim programs = 0
                Dim resultText = ""
                OnUi(Sub()
                         _tabs.SelectedIndex = 4
                         _gL5x.Text = SnapshotL5x
                         GateRead()
                         programs = _gProgram.Items.Count
                         _gOut.Text = IO.Path.Combine(SelfTestDir, "gate")
                         _gOverwrite.Checked = True
                         GateGenerate()
                         resultText = _gResult.Text
                     End Sub)
                Chk(programs > 0, "gate tab: Read L5X lists the programs", programs.ToString())
                Chk(resultText.StartsWith("DRAFT files written"), "gate tab: Generate writes the draft files", resultText.Split(ChrW(13))(0))
                Chk(IO.Directory.Exists(IO.Path.Combine(SelfTestDir, "gate")) AndAlso IO.Directory.GetFiles(IO.Path.Combine(SelfTestDir, "gate")).Length >= 4, "gate tab: files are in the output folder")
                Threading.Thread.Sleep(500)
                Snap(Me, "gate.png")
            Else
                _st.Add("SKIP  gate tab (needs --gate-l5x <file>)")
            End If

            ' 8. settings editor and project list
            Dim sres As List(Of String) = Nothing
            OnUi(Sub()
                     _tabs.SelectedIndex = 5
                     sres = _settings.SelfTest(SelfTestDir)
                 End Sub)
            For Each line In sres
                If line.StartsWith("FAIL") Then _stFails += 1
                _st.Add(line)
            Next
            Threading.Thread.Sleep(500)
            Snap(Me, "settings.png")
        Catch ex As Exception
            _stFails += 1
            _st.Add("FAIL  self-test stopped on an error: " & ex.ToString())
        End Try
        Try
            Dim head = "PlcBridge.Gui " & Program.Version & " self-test  " & DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") & "  " & If(_b.IsEmulator, "EMULATOR", "REAL PLC") & vbCrLf &
                       _cfgPath & vbCrLf &
                       _st.Where(Function(x) x.StartsWith("PASS")).Count().ToString() & " passed, " & _stFails.ToString() & " failed" & vbCrLf
            IO.File.WriteAllText(IO.Path.Combine(SelfTestDir, "selftest_gui.txt"), head & vbCrLf & String.Join(vbCrLf, _st) & vbCrLf)
        Catch
        End Try
        Try
            ' PLCBRIDGE_SELFTEST_SWITCH: finish by switching to that project, the way the picker does (minus the question)
            Dim other = Environment.GetEnvironmentVariable("PLCBRIDGE_SELFTEST_SWITCH")
            Invoke(New Action(Sub()
                                  If Not String.IsNullOrWhiteSpace(other) AndAlso IO.File.Exists(other) Then
                                      SwitchCore(other)
                                  Else
                                      _reallyClose = True
                                      Close()
                                  End If
                              End Sub))
        Catch
        End Try
    End Sub
End Class
