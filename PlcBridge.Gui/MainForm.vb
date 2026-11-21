Option Strict Off
Option Infer On

Imports System.Drawing
Imports System.Text.Json.Nodes
Imports System.Windows.Forms

' The bridge's window: what it is connected to, who holds the lease, what was written (with revert),
' the journal, a live feed of every call, and the operator's kill switch.
Partial Public Class MainForm
    Inherits Form

    Private ReadOnly _b As Bridge
    Private ReadOnly _cfg As BridgeConfig
    Private ReadOnly _cfgPath As String
    Private ReadOnly _mcp As McpServer
    Private ReadOnly _mcpError As String
    Private _runThread As Threading.Thread
    Private _pollThread As Threading.Thread
    Private _closing As Boolean = False
    Public SnapshotPath As String = Nothing
    Public ExitAfterSnapshot As Boolean = False
    Public SnapshotTab As Integer = -1
    Public SnapshotL5x As String = Nothing
    Private _tabs As TabControl
    Private _reallyClose As Boolean = False

    Private ReadOnly _val As New Dictionary(Of String, Label)
    Private ReadOnly _lvAct As New ListView()
    Private ReadOnly _lvWrites As New ListView()
    Private ReadOnly _lvJournal As New ListView()
    Private ReadOnly _log As New TextBox()
    Private ReadOnly _note As New TextBox()
    Private ReadOnly _btnDrop As New Button()
    Private ReadOnly _btnRevertSel As New Button()
    Private ReadOnly _btnRevertAll As New Button()
    Private ReadOnly _tray As New NotifyIcon()
    Private ReadOnly _statusBar As New StatusStrip()
    Private ReadOnly _statusText As New ToolStripStatusLabel()
    Private _writesSig As String = ""
    ' "New project" tab
    Private ReadOnly _gL5x As New TextBox()
    Private ReadOnly _gOut As New TextBox()
    Private ReadOnly _gProgram As New ComboBox()
    Private ReadOnly _gRoutine As New TextBox()
    Private ReadOnly _gRun As New ComboBox()
    Private ReadOnly _gShortcut As New TextBox()
    Private ReadOnly _gGateway As New TextBox()
    Private ReadOnly _gPermit As New NumericUpDown()
    Private ReadOnly _gArm As New NumericUpDown()
    Private ReadOnly _gOverwrite As New CheckBox()
    Private ReadOnly _gResult As New TextBox()
    Private _journalSig As String = ""
    Private _settings As SettingsPanel
    Private ReadOnly _pick As New ComboBox()
    Private ReadOnly _bandText As New Label()
    Public SwitchTo As String = Nothing
    Public CloseAfterS As Integer = 0

    Private Class PickItem
        Public File As String
        Public Label As String
        Public Overrides Function ToString() As String
            Return Label
        End Function
    End Class
    Public RestartRequested As Boolean = False

    Private Shared ReadOnly Good As Color = Color.FromArgb(0, 128, 0)
    Private Shared ReadOnly Bad As Color = Color.FromArgb(178, 34, 34)
    Private Shared ReadOnly Warn As Color = Color.FromArgb(176, 96, 0)
    Private Shared ReadOnly Dim1 As Color = Color.FromArgb(90, 90, 90)

    Public Sub New(b As Bridge, cfg As BridgeConfig, cfgPath As String, mcp As McpServer, mcpError As String)
        _b = b
        _cfg = cfg
        _cfgPath = cfgPath
        _mcp = mcp
        _mcpError = mcpError

        Text = "PlcBridge " & Program.Version & "  -  " & If(b.IsEmulator, "EMULATOR", "PLC " & cfg.Plc.Gateway) & "  -  " & IO.Path.GetFileName(cfg.ExchangeDir.TrimEnd("\"c, "/"c))
        Icon = SystemIcons.Application
        StartPosition = FormStartPosition.CenterScreen
        ClientSize = New Size(1100, 760)
        MinimumSize = New Size(820, 520)
        Font = New Font("Segoe UI", 9.0F)

        ProjectList.Add(_cfgPath)
        ProjectList.AddSiblings(_cfgPath)
        BuildTop()
        BuildTabs()
        BuildBand()
        _statusBar.Items.Add(_statusText)
        Controls.Add(_statusBar)
        _statusText.Text = cfgPath

        _tray.Icon = SystemIcons.Application
        _tray.Text = "PlcBridge"
        _tray.Visible = True
        Dim menu As New ContextMenuStrip()
        menu.Items.Add("Open", Nothing, Sub(s, e) RestoreFromTray())
        menu.Items.Add("Drop lease", Nothing, Sub(s, e) DropLease())
        menu.Items.Add("Exit (stops the bridge)", Nothing, Sub(s, e) Close())
        _tray.ContextMenuStrip = menu
        AddHandler _tray.DoubleClick, Sub(s, e) RestoreFromTray()

        AddHandler _b.Activity, AddressOf OnActivity
        AddHandler _b.Logged, AddressOf OnLogged
        Approval.Handler = AddressOf AskOnUi
    End Sub

    ' ---------------- layout ----------------
    ' Coloured strip across the top: which target this window is on, and the picker that moves it to another project.
    Private Sub BuildBand()
        Dim emu = _b.IsEmulator
        Dim ink = If(emu, Color.Black, Color.White)
        Dim band As New Panel With {.Dock = DockStyle.Top, .Height = 36, .Padding = New Padding(10, 5, 10, 5),
                                    .BackColor = If(emu, Color.FromArgb(255, 205, 110), Color.FromArgb(196, 40, 40))}
        _bandText.Text = If(emu, "EMULATOR  -  no PLC connected, nothing here reaches a machine", "REAL PLC  " & _cfg.Plc.Gateway & "  -  writes go to the machine")
        _bandText.ForeColor = ink
        _bandText.Font = New Font("Segoe UI", 11.0F, FontStyle.Bold)
        _bandText.AutoSize = False
        _bandText.Dock = DockStyle.Fill
        _bandText.TextAlign = ContentAlignment.MiddleLeft
        Dim cap As New Label With {.Text = "Switch to:", .ForeColor = ink, .AutoSize = False, .Width = 76, .Dock = DockStyle.Right, .TextAlign = ContentAlignment.MiddleRight}
        _pick.DropDownStyle = ComboBoxStyle.DropDownList
        _pick.Dock = DockStyle.Right
        _pick.Width = 300
        band.Controls.Add(_bandText)
        band.Controls.Add(cap)
        band.Controls.Add(_pick)
        Controls.Add(band)
        band.SendToBack()
        FillPicker()
        AddHandler _pick.DropDown, Sub(s, e) FillPicker()
        AddHandler _pick.SelectionChangeCommitted, Sub(s, e)
                                                       Dim it = TryCast(_pick.SelectedItem, PickItem)
                                                       If it Is Nothing OrElse String.Equals(it.File, _cfgPath, StringComparison.OrdinalIgnoreCase) Then Return
                                                       If Not RequestSwitch(it.File) Then FillPicker()
                                                   End Sub
    End Sub

    Private Sub FillPicker()
        _pick.BeginUpdate()
        _pick.Items.Clear()
        For Each p In ProjectList.Load()
            Dim it As New PickItem With {.File = p, .Label = ProjectList.Describe(p)}
            _pick.Items.Add(it)
            If String.Equals(p, _cfgPath, StringComparison.OrdinalIgnoreCase) Then _pick.SelectedItem = it
        Next
        _pick.EndUpdate()
    End Sub

    ' Moves this window to another project: this bridge stops, the window opens again on the other bridge.json.
    Private Function RequestSwitch(target As String) As Boolean
        If Not IO.File.Exists(target) Then
            MessageBox.Show(Me, "File not found:" & vbCrLf & target, "PlcBridge")
            Return False
        End If
        If MessageBox.Show(Me, "Switch this window to" & vbCrLf & vbCrLf & "    " & ProjectList.Describe(target) & vbCrLf & vbCrLf &
                           "The bridge for the current project stops: agents on it lose their connection, any lease is dropped and its PLC disarms." & vbCrLf &
                           "Each project keeps its own journal, undo list and settings.", "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return False
        SwitchCore(target)
        Return True
    End Function

    Private Sub SwitchCore(target As String)
        SwitchTo = target
        RequestRestart()
    End Sub

    Private Sub BuildTop()
        Dim top As New Panel With {.Dock = DockStyle.Top, .Height = 182, .Padding = New Padding(10, 8, 10, 4)}
        Dim grid As New TableLayoutPanel With {.Dock = DockStyle.Fill, .ColumnCount = 4, .RowCount = 5}
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 124))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 50))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 124))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 50))
        For i = 0 To 4
            grid.RowStyles.Add(New RowStyle(SizeType.Absolute, 25))
        Next
        Dim names = New String() {"Target", "PLC link", "Write mode", "Armed", "Lease", "Heartbeat", "MCP", "Online tools", "Undo", "Last error"}
        For i = 0 To names.Length - 1
            Dim cap As New Label With {.Text = names(i), .ForeColor = Dim1, .AutoSize = False, .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.MiddleLeft}
            Dim v As New Label With {.Text = "...", .AutoSize = False, .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.MiddleLeft, .Font = New Font("Segoe UI", 9.5F, FontStyle.Bold), .AutoEllipsis = True}
            grid.Controls.Add(cap, (i Mod 2) * 2, i \ 2)
            grid.Controls.Add(v, (i Mod 2) * 2 + 1, i \ 2)
            _val(names(i)) = v
        Next

        Dim buttons As New FlowLayoutPanel With {.Dock = DockStyle.Bottom, .Height = 36, .FlowDirection = FlowDirection.LeftToRight}
        _btnDrop.Text = "Drop lease (stop the agent's writes)"
        _btnDrop.AutoSize = True
        _btnDrop.Height = 28
        AddHandler _btnDrop.Click, Sub(s, e) DropLease()
        Dim btnFolder As New Button With {.Text = "Open bridge folder", .AutoSize = True, .Height = 28}
        AddHandler btnFolder.Click, Sub(s, e)
                                        Try
                                            Process.Start(New ProcessStartInfo(_cfg.ExchangeDir) With {.UseShellExecute = True})
                                        Catch
                                        End Try
                                    End Sub
        Dim btnDemo As New Button With {.Text = "Show the approval dialog (demo)", .AutoSize = True, .Height = 28}
        AddHandler btnDemo.Click, Sub(s, e)
                                      Dim t As New Threading.Thread(Sub()
                                                                        Dim o = Approval.Ask("PlcBridge: approve download? (DEMO)",
                                                                                             "PlcBridge was asked to DOWNLOAD a project to a controller." & vbCrLf & vbCrLf &
                                                                                             "Target:    AB_ETHIP-1\192.168.1.10" & vbCrLf & "Project:   DEMO_ONLY.ACD" & vbCrLf &
                                                                                             "Mode now:  Run" & vbCrLf & "Permit:    NONE FROM THE MACHINE." & vbCrLf & vbCrLf &
                                                                                             "THIS IS A DEMO. Nothing happens whatever you answer.", "192.168.1.10", 30)
                                                                        _b.Log("approval demo: approved=" & o.Approved.ToString() & " method=" & o.Method & " detail=" & o.Detail)
                                                                    End Sub) With {.IsBackground = True}
                                      t.Start()
                                  End Sub
        buttons.Controls.Add(_btnDrop)
        buttons.Controls.Add(btnFolder)
        buttons.Controls.Add(btnDemo)

        top.Controls.Add(grid)
        top.Controls.Add(buttons)
        Controls.Add(top)
    End Sub

    Private Shared Sub SetupList(lv As ListView, ParamArray cols As String())
        lv.Dock = DockStyle.Fill
        lv.View = View.Details
        lv.FullRowSelect = True
        lv.GridLines = True
        lv.HideSelection = False
        For Each c In cols
            Dim p = c.Split("|"c)
            lv.Columns.Add(p(0), Integer.Parse(p(1)))
        Next
    End Sub

    Private Sub BuildTabs()
        Dim tabs As New TabControl With {.Dock = DockStyle.Fill}
        _tabs = tabs

        Dim tAct As New TabPage("Activity")
        SetupList(_lvAct, "Time|70", "From|70", "Call|150", "Result|60", "ms|50", "Error|420", "Request|190")
        tAct.Controls.Add(_lvAct)

        Dim tWr As New TabPage("Writes (undo)")
        SetupList(_lvWrites, "Time|130", "By|140", "Tags and the value each goes back to|520", "Request|200")
        Dim wrButtons As New FlowLayoutPanel With {.Dock = DockStyle.Bottom, .Height = 38}
        _btnRevertSel.Text = "Revert selected"
        _btnRevertSel.AutoSize = True
        _btnRevertSel.Height = 28
        _btnRevertAll.Text = "Revert ALL"
        _btnRevertAll.AutoSize = True
        _btnRevertAll.Height = 28
        AddHandler _btnRevertSel.Click, Sub(s, e)
                                            If _lvWrites.SelectedItems.Count = 0 Then
                                                MessageBox.Show(Me, "Select a write first.", "PlcBridge")
                                                Return
                                            End If
                                            Revert(CStr(_lvWrites.SelectedItems(0).Tag))
                                        End Sub
        AddHandler _btnRevertAll.Click, Sub(s, e) Revert(Nothing)
        wrButtons.Controls.Add(_btnRevertSel)
        wrButtons.Controls.Add(_btnRevertAll)
        tWr.Controls.Add(_lvWrites)
        tWr.Controls.Add(wrButtons)

        Dim tJ As New TabPage("Journal")
        SetupList(_lvJournal, "Time|130", "Who|130", "Kind|70", "Text|680")
        Dim jBar As New Panel With {.Dock = DockStyle.Bottom, .Height = 36, .Padding = New Padding(4)}
        Dim btnNote As New Button With {.Text = "Add note", .Dock = DockStyle.Right, .Width = 100}
        _note.Dock = DockStyle.Fill
        AddHandler btnNote.Click, Sub(s, e) AddNote()
        AddHandler _note.KeyDown, Sub(s, e)
                                      If e.KeyCode = Keys.Enter Then
                                          e.SuppressKeyPress = True
                                          AddNote()
                                      End If
                                  End Sub
        jBar.Controls.Add(_note)
        jBar.Controls.Add(btnNote)
        tJ.Controls.Add(_lvJournal)
        tJ.Controls.Add(jBar)

        Dim tLog As New TabPage("Log")
        _log.Dock = DockStyle.Fill
        _log.Multiline = True
        _log.ReadOnly = True
        _log.ScrollBars = ScrollBars.Both
        _log.WordWrap = False
        _log.Font = New Font("Consolas", 9.0F)
        tLog.Controls.Add(_log)

        tabs.TabPages.Add(tAct)
        tabs.TabPages.Add(tWr)
        tabs.TabPages.Add(tJ)
        tabs.TabPages.Add(tLog)
        tabs.TabPages.Add(BuildGateTab())
        Dim tSet As New TabPage("Projects and settings")
        _settings = New SettingsPanel(_b, _cfgPath, AddressOf RequestRestart)
        tSet.Controls.Add(_settings)
        tabs.TabPages.Add(tSet)
        Controls.Add(tabs)
        tabs.BringToFront()
    End Sub

    ' ---------------- "New project": gate generator ----------------
    Private Function BuildGateTab() As TabPage
        Dim tab As New TabPage("New project (gate)")
        Dim leftPane As New Panel With {.Dock = DockStyle.Left, .Width = 570}
        Dim grid As New TableLayoutPanel With {.Dock = DockStyle.Top, .Height = 346, .ColumnCount = 3, .RowCount = 10, .Padding = New Padding(8)}
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 205))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 100))
        For i = 0 To 9
            grid.RowStyles.Add(New RowStyle(SizeType.Absolute, 33))
        Next
        Dim row = 0
        Dim addRow = Sub(caption As String, c As Control, extra As Control)
                      grid.Controls.Add(New Label With {.Text = caption, .AutoSize = False, .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.MiddleLeft}, 0, row)
                      c.Dock = DockStyle.Fill
                      grid.Controls.Add(c, 1, row)
                      If extra IsNot Nothing Then
                          extra.Dock = DockStyle.Fill
                          grid.Controls.Add(extra, 2, row)
                      End If
                      row += 1
                  End Sub
        Dim bL5x As New Button With {.Text = "Browse..."}
        Dim bOut As New Button With {.Text = "Browse..."}
        Dim bRead As New Button With {.Text = "Read L5X"}
        _gRoutine.Text = "B11_LLM_Bridge"
        _gProgram.DropDownStyle = ComboBoxStyle.DropDownList
        _gRun.DropDownStyle = ComboBoxStyle.DropDown
        _gPermit.Minimum = 10
        _gPermit.Maximum = 600
        _gPermit.Value = 120
        _gArm.Minimum = 1
        _gArm.Maximum = 480
        _gArm.Value = 30
        _gOverwrite.Text = "Overwrite existing files"
        addRow("Controller export (L5X)", _gL5x, bL5x)
        addRow("Output folder", _gOut, bOut)
        addRow("Program for the routine", _gProgram, bRead)
        addRow("Routine name", _gRoutine, Nothing)
        addRow("Machine-running tag (BOOL)", _gRun, Nothing)
        addRow("HMI shortcut name", _gShortcut, Nothing)
        addRow("PLC address", _gGateway, Nothing)
        addRow("Permit time (s)", _gPermit, Nothing)
        addRow("Armed time limit (min)", _gArm, Nothing)
        addRow("", _gOverwrite, Nothing)

        Dim bar As New FlowLayoutPanel With {.Dock = DockStyle.Top, .Height = 40, .Padding = New Padding(8, 2, 8, 2)}
        Dim bGen As New Button With {.Text = "Generate draft files", .AutoSize = True, .Height = 30}
        Dim bOpen As New Button With {.Text = "Open output folder", .AutoSize = True, .Height = 30}
        bar.Controls.Add(bGen)
        bar.Controls.Add(bOpen)
        _gResult.Dock = DockStyle.Fill
        _gResult.Multiline = True
        _gResult.ReadOnly = True
        _gResult.ScrollBars = ScrollBars.Both
        _gResult.WordWrap = False
        _gResult.Font = New Font("Consolas", 9.0F)
        _gResult.Text = "Makes the DRAFT files a Logix project needs before PlcBridge may write to it:" & vbCrLf &
                        "  - a routine to import (arm, heartbeat watchdog, time limit, machine permit) and the JSR rung to add" & vbCrLf &
                        "  - a FactoryTalk View ME display (arm / disarm / permit)" & vbCrLf &
                        "  - a starting bridge.json and a README" & vbCrLf & vbCrLf &
                        "Nothing is imported or downloaded. Choose a whole-controller L5X export, press Read L5X, then Generate."

        AddHandler bL5x.Click, Sub(s, e)
                                   Using d As New OpenFileDialog With {.Title = "Controller export", .Filter = "Logix export (*.L5X)|*.L5X"}
                                       If d.ShowDialog(Me) = DialogResult.OK Then
                                           _gL5x.Text = d.FileName
                                           If _gOut.Text.Trim() = "" Then _gOut.Text = IO.Path.Combine(IO.Path.GetDirectoryName(d.FileName), "PlcBridge_gate")
                                           GateRead()
                                       End If
                                   End Using
                               End Sub
        AddHandler bOut.Click, Sub(s, e)
                                   Using d As New FolderBrowserDialog()
                                       If d.ShowDialog(Me) = DialogResult.OK Then _gOut.Text = d.SelectedPath
                                   End Using
                               End Sub
        AddHandler bRead.Click, Sub(s, e) GateRead()
        AddHandler bGen.Click, Sub(s, e) GateGenerate()
        AddHandler bOpen.Click, Sub(s, e)
                                    Try
                                        If IO.Directory.Exists(_gOut.Text.Trim()) Then Process.Start(New ProcessStartInfo(_gOut.Text.Trim()) With {.UseShellExecute = True})
                                    Catch
                                    End Try
                                End Sub
        leftPane.Controls.Add(bar)
        leftPane.Controls.Add(grid)
        tab.Controls.Add(_gResult)
        tab.Controls.Add(leftPane)
        Return tab
    End Function

    Private Sub GateRead()
        Dim l5xFile = _gL5x.Text.Trim()
        If l5xFile = "" Then Return
        Try
            Cursor = Cursors.WaitCursor
            Dim i = GateGen.Inspect(l5xFile)
            _gProgram.Items.Clear()
            For Each pr In DirectCast(i("programs"), List(Of Object))
                _gProgram.Items.Add(CStr(DirectCast(pr, Dictionary(Of String, Object))("name")))
            Next
            Dim sug = CStr(i("suggested_program"))
            If sug IsNot Nothing AndAlso _gProgram.Items.Contains(sug) Then _gProgram.SelectedItem = sug
            _gRun.Items.Clear()
            For Each c In DirectCast(i("run_tag_candidates"), List(Of String))
                _gRun.Items.Add(c)
            Next
            If _gShortcut.Text.Trim() = "" Then _gShortcut.Text = CStr(i("controller"))
            Dim present = DirectCast(i("gate_tags_already_present"), List(Of String))
            _gResult.Text = "Controller " & CStr(i("controller")) & "  (" & CStr(i("processor")) & ", v" & CStr(i("software_revision")) & ")" & vbCrLf &
                            _gProgram.Items.Count.ToString() & " program(s); suggested: " & sug & vbCrLf &
                            If(CBool(i("has_gate")), "This project ALREADY HAS a gate (LLM_Enable / LLM_Active exist). Generating gives you a new draft to compare, not something to import blindly.",
                               "No gate in this project yet.") & vbCrLf &
                            If(present.Count > 0, "Gate tags present: " & String.Join(", ", present) & vbCrLf, "") &
                            "Machine permit in the project: " & If(CBool(i("has_machine_permit")), "yes", "no") & vbCrLf &
                            "Safety tags: " & CStr(i("safety_tags")) & vbCrLf & vbCrLf &
                            "Pick the machine-running tag yourself (the list holds guesses from tag names); leave it empty for none."
        Catch ex As Exception
            _gResult.Text = "Could not read the L5X:" & vbCrLf & ex.Message
        Finally
            Cursor = Cursors.Default
        End Try
    End Sub

    Private Sub GateGenerate()
        Dim o As New GateOptions With {
            .L5x = _gL5x.Text.Trim(), .OutFolder = _gOut.Text.Trim(), .Program = If(_gProgram.SelectedItem Is Nothing, "", CStr(_gProgram.SelectedItem)),
            .Routine = _gRoutine.Text.Trim(), .RunTag = _gRun.Text.Trim(), .Shortcut = _gShortcut.Text.Trim(), .Gateway = _gGateway.Text.Trim(),
            .PermitS = CInt(_gPermit.Value), .ArmLimitMin = CInt(_gArm.Value), .Overwrite = _gOverwrite.Checked}
        If o.L5x = "" OrElse o.OutFolder = "" Then
            MessageBox.Show(Me, "Choose the L5X export and an output folder first.", "PlcBridge")
            Return
        End If
        Try
            Cursor = Cursors.WaitCursor
            Dim r = GateGen.Generate(o)
            _b.Journal("operator (window)", "gate", "gate draft generated for " & CStr(r("controller")) & " in " & o.OutFolder)
            Dim sb As New System.Text.StringBuilder()
            sb.AppendLine("DRAFT files written. Nothing was imported or downloaded.")
            sb.AppendLine()
            For Each kv In DirectCast(r("files"), Dictionary(Of String, String))
                sb.AppendLine("  " & kv.Value)
            Next
            sb.AppendLine()
            sb.AppendLine("Program " & CStr(r("program")) & ", routine " & CStr(r("routine")) & If(CBool(r("jsr_already_in_program")), "  (already called by a JSR)", "  -> add the rung " & CStr(r("jsr_rung")) & " to " & CStr(r("main_routine"))))
            sb.AppendLine()
            sb.AppendLine("Rungs:")
            Dim n = 0
            For Each rg In DirectCast(r("rungs"), List(Of String))
                sb.AppendLine("  " & n.ToString().PadLeft(2) & "  " & rg)
                n += 1
            Next
            Dim ws = DirectCast(r("warnings"), List(Of String))
            If ws.Count > 0 Then
                sb.AppendLine()
                sb.AppendLine("CHECK THESE:")
                For Each w In ws
                    sb.AppendLine("  ! " & w)
                Next
            End If
            sb.AppendLine()
            sb.AppendLine("Next: read README_GATE.txt in the output folder.")
            _gResult.Text = sb.ToString()
        Catch ex As Exception
            _gResult.Text = "Not generated:" & vbCrLf & ex.Message
        Finally
            Cursor = Cursors.Default
        End Try
    End Sub

    ' ---------------- life cycle ----------------
    Protected Overrides Sub OnLoad(e As EventArgs)
        MyBase.OnLoad(e)
        _runThread = New Threading.Thread(Sub()
                                              Try
                                                  _b.Run()
                                              Catch ex As Exception
                                                  _b.Log("bridge stopped on an error: " & ex.Message)
                                              End Try
                                          End Sub) With {.IsBackground = True}
        _runThread.Start()
        _pollThread = New Threading.Thread(AddressOf PollLoop) With {.IsBackground = True}
        _pollThread.Start()
        If _mcpError IsNot Nothing Then _statusText.Text = _mcpError
        If SnapshotTab >= 0 AndAlso SnapshotTab < _tabs.TabPages.Count Then _tabs.SelectedIndex = SnapshotTab
        If SnapshotL5x IsNot Nothing Then
            _gL5x.Text = SnapshotL5x
            _gOut.Text = IO.Path.Combine(IO.Path.GetDirectoryName(SnapshotL5x), "PlcBridge_gate")
            GateRead()
        End If
        If SelfTestDir IsNot Nothing Then StartSelfTest()
        If CloseAfterS > 0 Then
            ' --close-after <s>: closes the window the way the X button does (close test)
            Dim ct As New System.Windows.Forms.Timer With {.Interval = CloseAfterS * 1000}
            AddHandler ct.Tick, Sub(s, ev)
                                    ct.Stop()
                                    Close()
                                End Sub
            ct.Start()
        End If
        If SnapshotPath IsNot Nothing Then
            Dim t As New System.Windows.Forms.Timer With {.Interval = 5000}
            AddHandler t.Tick, Sub(s, ev)
                                   t.Stop()
                                   Try
                                       Using bmp As New Bitmap(Width, Height)
                                           DrawToBitmap(bmp, New Rectangle(0, 0, Width, Height))
                                           bmp.Save(SnapshotPath, Imaging.ImageFormat.Png)
                                       End Using
                                   Catch ex As Exception
                                       _b.Log("snapshot failed: " & ex.Message)
                                   End Try
                                   If ExitAfterSnapshot Then
                                       _reallyClose = True
                                       Close()
                                   End If
                               End Sub
            t.Start()
        End If
    End Sub

    Protected Overrides Sub OnResize(e As EventArgs)
        MyBase.OnResize(e)
        If WindowState = FormWindowState.Minimized Then Hide()
    End Sub

    ' Closes the window; GuiMain starts it again once this instance has let go of the project.
    Private Sub RequestRestart()
        RestartRequested = True
        _reallyClose = True
        Close()
    End Sub

    Private Sub RestoreFromTray()
        Show()
        If WindowState = FormWindowState.Minimized Then WindowState = FormWindowState.Normal
        Activate()
    End Sub

    Protected Overrides Sub OnFormClosing(e As FormClosingEventArgs)
        ' PLCBRIDGE_TEST_CLOSE_YES=1 answers the question below with Yes (used by the close test only)
        Dim autoYes = Environment.GetEnvironmentVariable("PLCBRIDGE_TEST_CLOSE_YES") = "1"
        If Not _reallyClose AndAlso e.CloseReason = CloseReason.UserClosing AndAlso Not autoYes Then
            RestoreFromTray()
            Dim r = MessageBox.Show(Me, "Stop the bridge?" & vbCrLf & vbCrLf & "Agents lose their connection, any lease is dropped and the PLC disarms." & vbCrLf &
                                    "(Minimize instead to keep it running in the tray.)", "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
            If r <> DialogResult.Yes Then
                e.Cancel = True
                Return
            End If
        End If
        _reallyClose = True
        _closing = True
        Approval.Handler = Nothing
        ' The window goes away at once; the bridge then gets a few seconds to stop cleanly.
        ' If anything hangs (a PLC that does not answer, a client holding the MCP port), the guard ends the program anyway.
        ' Either way the heartbeat stops, so the PLC disarms.
        _b.Log("window closing" & If(RestartRequested, " (reopening on " & If(SwitchTo, _cfgPath) & ")", ""))
        Hide()
        _tray.Visible = False
        GuiMain.NextCfg = If(RestartRequested, If(SwitchTo, _cfgPath), Nothing)
        Dim guard As New Threading.Thread(Sub()
                                              Threading.Thread.Sleep(7000)
                                              _b.Log("window closing: clean stop took too long, ending the program")
                                              GuiMain.FinishAndExit()
                                          End Sub) With {.IsBackground = True}
        guard.Start()
        Try
            _b.StopBridge()
            Dim joined = True
            If _runThread IsNot Nothing Then joined = _runThread.Join(4000)
            If Not joined Then _b.Log("window closing: bridge loop still busy after 4 s")
            If _mcp IsNot Nothing Then _mcp.StopServer()
            _b.Log("window closed")
        Catch
        End Try
        _tray.Dispose()
        MyBase.OnFormClosing(e)
    End Sub

    ' ---------------- from the bridge (other threads) ----------------
    Private Sub Ui(a As Action)
        If _closing OrElse Not IsHandleCreated Then Return
        Try
            BeginInvoke(a)
        Catch
        End Try
    End Sub

    Private Sub OnActivity(time As DateTime, id As String, source As String, op As String, ok As Boolean, ms As Integer, note As String)
        Ui(New Action(Sub()
                          Dim it As New ListViewItem(New String() {time.ToString("HH:mm:ss"), source, op, If(ok, "ok", "FAILED"), ms.ToString(), note, id})
                          If Not ok Then it.ForeColor = Bad
                          _lvAct.Items.Insert(0, it)
                          While _lvAct.Items.Count > 500
                              _lvAct.Items.RemoveAt(_lvAct.Items.Count - 1)
                          End While
                      End Sub))
    End Sub

    Private Sub OnLogged(line As String)
        Ui(New Action(Sub()
                          If _log.TextLength > 200000 Then _log.Text = _log.Text.Substring(100000)
                          _log.AppendText(line & vbCrLf)
                      End Sub))
    End Sub

    ' Called by Approval.Ask on the thread that is doing the download / mode change. Blocks it until the person answers.
    Private Function AskOnUi(title As String, text As String, timeoutS As Integer) As String
        If _closing OrElse Not IsHandleCreated Then Return Nothing
        Dim ans As String = Nothing
        Invoke(New Action(Sub()
                              RestoreFromTray()
                              Using f As New ApprovalForm(title, text, timeoutS)
                                  f.ShowDialog(Me)
                                  ans = f.Answer
                              End Using
                          End Sub))
        Return ans
    End Function

    Private Sub PollLoop()
        Dim n = 0
        While Not _closing
            Try
                Dim st = _b.Execute("status", Nothing, "gui", "gui")
                Dim undo = _b.UndoSnapshot()
                Dim jr As Dictionary(Of String, Object) = Nothing
                If n Mod 3 = 0 Then jr = _b.Execute("journal_read", New JsonObject From {{"n", 300}}, "gui", "gui")
                Ui(New Action(Sub() Apply(st, undo, jr)))
            Catch
            End Try
            n += 1
            Threading.Thread.Sleep(1000)
        End While
    End Sub

    ' ---------------- painting the state ----------------
    Private Sub SetVal(name As String, text As String, color As Color)
        Dim l = _val(name)
        If l.Text <> text Then l.Text = text
        If l.ForeColor <> color Then l.ForeColor = color
    End Sub

    Private Shared Function G(d As Dictionary(Of String, Object), key As String) As Object
        Dim v As Object = Nothing
        If d IsNot Nothing AndAlso d.TryGetValue(key, v) Then Return v
        Return Nothing
    End Function

    Private Sub Apply(st As Dictionary(Of String, Object), undo As List(Of UndoEntry), jr As Dictionary(Of String, Object))
        Dim armed = G(st, "armed")
        Dim lease = TryCast(G(st, "lease"), Dictionary(Of String, Object))
        SetVal("Target", CStr(G(st, "target")), If(_b.IsEmulator, Warn, Color.Black))
        If armed Is Nothing Then
            SetVal("PLC link", "NO ANSWER from the PLC", Bad)
            SetVal("Armed", "unknown", Dim1)
        Else
            SetVal("PLC link", "answering", Good)
            If CBool(armed) Then
                SetVal("Armed", "ARMED: writes can reach the PLC (" & _cfg.ArmTag & " = 1)", Bad)
            Else
                SetVal("Armed", "not armed (" & _cfg.ArmTag & " = 0)", Good)
            End If
        End If
        SetVal("Write mode", CStr(G(st, "mode")) & If(CBool(G(st, "require_lease")), ", lease required", "") & If(CBool(G(st, "require_armed")), ", must be armed", ""),
               If(CStr(G(st, "mode")) = "open", Warn, Color.Black))
        If lease Is Nothing Then
            SetVal("Lease", "none (nobody can write)", Good)
            _btnDrop.Enabled = False
        Else
            SetVal("Lease", CStr(G(lease, "holder")) & " via " & CStr(G(lease, "source")) & ", " & CStr(G(lease, "expires_in_s")) & " s left, held " & CStr(G(lease, "held_s")) & " s", Warn)
            _btnDrop.Enabled = True
        End If
        If CBool(G(st, "heartbeat_running")) Then
            SetVal("Heartbeat", If(CBool(G(st, "heartbeat_ok")), "running", "running, but writes to the PLC are failing"), If(CBool(G(st, "heartbeat_ok")), Warn, Bad))
        Else
            SetVal("Heartbeat", "stopped (no lease)", Good)
        End If
        Dim mcp = CStr(G(st, "mcp"))
        SetVal("MCP", If(String.IsNullOrEmpty(mcp), If(_mcpError, "off"), mcp), If(String.IsNullOrEmpty(mcp) AndAlso _mcpError IsNot Nothing, Bad, Color.Black))
        SetVal("Online tools", If(_cfg.Studio5000.AllowOnline, "ON: download / mode change possible, each asks here first", "off"), If(_cfg.Studio5000.AllowOnline, Warn, Good))
        SetVal("Undo", CStr(G(st, "undo_count")) & " write request(s) can be reverted", Color.Black)
        Dim err = CStr(G(st, "last_error"))
        SetVal("Last error", If(String.IsNullOrEmpty(err), "-", err), If(String.IsNullOrEmpty(err), Dim1, Bad))
        _tray.Text = Truncate("PlcBridge " & If(_b.IsEmulator, "emulator", _cfg.Plc.Gateway) & If(lease Is Nothing, "", " - lease: " & CStr(G(lease, "holder"))), 60)

        ' writes
        Dim sig = undo.Count.ToString() & "|" & If(undo.Count > 0, undo(undo.Count - 1).Id, "")
        If sig <> _writesSig Then
            _writesSig = sig
            _lvWrites.BeginUpdate()
            _lvWrites.Items.Clear()
            For i = undo.Count - 1 To 0 Step -1
                Dim u = undo(i)
                Dim parts = u.Records.Select(Function(r) r.Name & " <- " & r.OldValue.ToString())
                Dim it As New ListViewItem(New String() {u.Time, u.Holder, String.Join(";  ", parts), u.Id})
                it.Tag = u.Id
                _lvWrites.Items.Add(it)
            Next
            _lvWrites.EndUpdate()
            _btnRevertSel.Enabled = undo.Count > 0
            _btnRevertAll.Enabled = undo.Count > 0
        End If

        ' journal
        If jr IsNot Nothing Then
            Dim entries = TryCast(G(jr, "entries"), List(Of Object))
            If entries IsNot Nothing Then
                Dim jsig = CStr(G(jr, "total")) & "|" & entries.Count.ToString()
                If jsig <> _journalSig Then
                    _journalSig = jsig
                    _lvJournal.BeginUpdate()
                    _lvJournal.Items.Clear()
                    For i = entries.Count - 1 To 0 Step -1
                        Dim o = TryCast(entries(i), JsonNode)
                        If o Is Nothing Then Continue For
                        _lvJournal.Items.Add(New ListViewItem(New String() {JS(o, "t"), JS(o, "who"), JS(o, "kind"), JS(o, "text")}))
                    Next
                    _lvJournal.EndUpdate()
                End If
            End If
        End If
    End Sub

    Private Shared Function JS(o As JsonNode, key As String) As String
        Try
            Dim v = o(key)
            Return If(v Is Nothing, "", v.ToString())
        Catch
            Return ""
        End Try
    End Function

    Private Shared Function Truncate(s As String, n As Integer) As String
        Return If(s.Length <= n, s, s.Substring(0, n))
    End Function

    ' ---------------- operator actions ----------------
    Private Sub DropLease()
        RestoreFromTray()
        If MessageBox.Show(Me, "Drop the lease?" & vbCrLf & vbCrLf & "The heartbeat stops and the PLC disarms within 2 s. The agent's next write is refused; a person must re-arm at the machine.",
                           "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return
        _b.DropLease("operator, at the PlcBridge window")
        _b.Log("lease dropped by the operator at the window")
    End Sub

    Private Sub AddNote()
        Dim t = _note.Text.Trim()
        If t = "" Then Return
        _note.Clear()
        Dim th As New Threading.Thread(Sub() _b.Execute("journal_add", New JsonObject From {{"text", t}}, _b.NewId("g"), "gui")) With {.IsBackground = True}
        th.Start()
    End Sub

    ' Puts tags back to the values they had before a write. Goes through the same gate as an agent:
    ' it needs the lease (taken here for a moment) and the PLC armed.
    Private Sub Revert(requestId As String)
        Dim what = If(requestId Is Nothing, "ALL " & _lvWrites.Items.Count.ToString() & " write requests", "write request " & requestId)
        If MessageBox.Show(Me, "Revert " & what & "?" & vbCrLf & vbCrLf & "The tags are written back to their earlier values in the PLC now.",
                           "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return
        Dim th As New Threading.Thread(
            Sub()
                Dim m = RevertCore(requestId, what)
                Ui(New Action(Sub() MessageBox.Show(Me, m, "PlcBridge")))
            End Sub) With {.IsBackground = True}
        th.Start()
    End Sub

    ' The revert itself (no dialogs). Takes the lease for a moment, like any other writer.
    Private Function RevertCore(requestId As String, what As String) As String
        Dim msg As String
        Dim leaseId As String = Nothing
        Try
            Dim l = _b.Execute("lease_acquire", New JsonObject From {{"holder", "operator (window)"}, {"ttl_s", 30}}, _b.NewId("g"), "gui")
            If Not CBool(l("ok")) Then
                msg = "Could not take the lease: " & CStr(G(l, "error")) & vbCrLf & vbCrLf & "If an agent holds it, use Drop lease first."
            Else
                leaseId = CStr(G(l, "lease"))
                Threading.Thread.Sleep(1500)   ' let the heartbeat reach the PLC so it reports armed
                Dim rq As New JsonObject From {{"lease", leaseId}}
                If requestId Is Nothing Then
                    rq("all") = True
                Else
                    rq("request") = requestId
                End If
                Dim r = _b.Execute("revert", rq, _b.NewId("g"), "gui")
                msg = If(CBool(r("ok")), "Reverted " & what & ".", "Revert did not complete:" & vbCrLf & If(CStr(G(r, "error")), _b.ToJson(G(r, "results"))))
            End If
        Catch ex As Exception
            msg = "Revert failed: " & ex.Message
        End Try
        If leaseId IsNot Nothing Then
            Try
                _b.Execute("lease_release", New JsonObject From {{"lease", leaseId}}, _b.NewId("g"), "gui")
            Catch
            End Try
        End If
        Return msg
    End Function
End Class
