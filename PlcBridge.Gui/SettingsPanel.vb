Option Strict Off
Option Infer On

Imports System.Drawing
Imports System.Text.Json
Imports System.Windows.Forms

' The bridge.json files this PC knows about (one per Logix project). Kept in %APPDATA%\PlcBridge\projects.json.
Public Class ProjectList
    Public Shared Function StoreFile() As String
        Dim over = Environment.GetEnvironmentVariable("PLCBRIDGE_PROJECTS_FILE")
        If Not String.IsNullOrWhiteSpace(over) Then Return over
        Dim dir = IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlcBridge")
        IO.Directory.CreateDirectory(dir)
        Return IO.Path.Combine(dir, "projects.json")
    End Function

    Private Shared Function LastFile() As String
        Return IO.Path.Combine(IO.Path.GetDirectoryName(StoreFile()), "last_project.txt")
    End Function

    ' The project the window was last opened on (so a start without a project reopens it). Nothing if unknown or gone.
    Public Shared Function LastUsed() As String
        Try
            Dim f = LastFile()
            If IO.File.Exists(f) Then
                Dim p = IO.File.ReadAllText(f).Trim()
                If p <> "" AndAlso IO.File.Exists(p) Then Return p
            End If
        Catch
        End Try
        Return Nothing
    End Function

    Public Shared Sub SetLastUsed(file As String)
        Try
            IO.File.WriteAllText(LastFile(), IO.Path.GetFullPath(file))
        Catch
        End Try
    End Sub

    ' Writes a starting bridge.json (locked: no tag writes until someone edits it) in the folder, on its own MCP port.
    Public Shared Function CreateProject(folder As String) As String
        Dim file = IO.Path.Combine(folder, "bridge.json")
        If IO.File.Exists(file) Then
            Add(file)
            Return "That folder already has a bridge.json; it was added to the list."
        End If
        Dim used As New HashSet(Of Integer)
        For Each p In Load()
            Try
                used.Add(BridgeConfig.LoadRaw(p).Mcp.Port)
            Catch
            End Try
        Next
        Dim port = 8765
        While used.Contains(port)
            port += 1
        End While
        Dim c As New BridgeConfig With {.Mode = "locked"}
        c.Mcp.Port = port
        IO.File.WriteAllText(file, c.Render())
        Add(file)
        Return "Created " & file & " (locked, MCP port " & port.ToString() & "). Open it in a new window and set the PLC address."
    End Function

    Public Shared Function Load() As List(Of String)
        Try
            Dim f = StoreFile()
            If IO.File.Exists(f) Then
                Dim l = JsonSerializer.Deserialize(Of List(Of String))(IO.File.ReadAllText(f))
                If l IsNot Nothing Then Return l
            End If
        Catch
        End Try
        Return New List(Of String)
    End Function

    Public Shared Sub Save(l As List(Of String))
        Try
            IO.File.WriteAllText(StoreFile(), JsonSerializer.Serialize(l, New JsonSerializerOptions With {.WriteIndented = True}))
        Catch
        End Try
    End Sub

    Public Shared Function Add(file As String) As List(Of String)
        Dim l = Load()
        Dim full = IO.Path.GetFullPath(file)
        If Not l.Any(Function(x) String.Equals(x, full, StringComparison.OrdinalIgnoreCase)) Then
            l.Add(full)
            Save(l)
        End If
        Return l
    End Function

    ' "folder  -  emulator" / "folder  -  PLC 192.168.1.10", for lists and the project picker.
    Public Shared Function Describe(file As String) As String
        Dim name = IO.Path.GetFileName(IO.Path.GetDirectoryName(file))
        Try
            If Not IO.File.Exists(file) Then Return name & "  -  (file missing)"
            Dim c = BridgeConfig.LoadRaw(file)
            Return name & "  -  " & If(c.Emulator.Enabled, "emulator", "PLC " & c.Plc.Gateway)
        Catch
            Return name & "  -  (cannot read)"
        End Try
    End Function

    ' Adds the other projects that sit beside this one (folders next to it that hold a bridge.json).
    Public Shared Sub AddSiblings(file As String)
        Try
            Dim parent = IO.Path.GetDirectoryName(IO.Path.GetDirectoryName(IO.Path.GetFullPath(file)))
            For Each d In IO.Directory.GetDirectories(parent)
                Dim f = IO.Path.Combine(d, "bridge.json")
                If IO.File.Exists(f) Then Add(f)
            Next
        Catch
        End Try
    End Sub

    Public Shared Function Remove(file As String) As List(Of String)
        Dim l = Load()
        l.RemoveAll(Function(x) String.Equals(x, file, StringComparison.OrdinalIgnoreCase))
        Save(l)
        Return l
    End Function
End Class

' Tab "Projects and settings": the list of projects, and an editor for this window's bridge.json.
' A change is written to the file only; the running bridge keeps its old settings until it is restarted.
Public Class SettingsPanel
    Inherits UserControl

    Private ReadOnly _b As Bridge
    Private ReadOnly _cfgPath As String
    Private ReadOnly _restart As Action
    Private ReadOnly _lv As New ListView()
    Private ReadOnly _f As New Dictionary(Of String, Control)
    Private ReadOnly _block As New TextBox()
    Private ReadOnly _allow As New TextBox()
    Private ReadOnly _status As New Label()

    Public Sub New(b As Bridge, cfgPath As String, restart As Action)
        _b = b
        _cfgPath = cfgPath
        _restart = restart
        Dock = DockStyle.Fill
        BuildProjects()
        BuildEditor()
        ProjectList.Add(_cfgPath)
        FillProjects()
        LoadIntoControls(BridgeConfig.LoadRaw(_cfgPath))
    End Sub

    ' ---------------- projects ----------------
    Private Sub BuildProjects()
        Dim box As New GroupBox With {.Text = "Projects on this PC (one bridge.json each)", .Dock = DockStyle.Top, .Height = 176, .Padding = New Padding(8)}
        _lv.Dock = DockStyle.Fill
        _lv.View = View.Details
        _lv.FullRowSelect = True
        _lv.HideSelection = False
        _lv.MultiSelect = False
        _lv.Columns.Add("Project", 170)
        _lv.Columns.Add("Target", 190)
        _lv.Columns.Add("Writes", 110)
        _lv.Columns.Add("bridge.json", 430)
        Dim side As New FlowLayoutPanel With {.Dock = DockStyle.Right, .Width = 212, .FlowDirection = FlowDirection.TopDown, .WrapContents = False}
        Dim bOpen As New Button With {.Text = "Open in a new window", .Width = 200, .Height = 29}
        Dim bAdd As New Button With {.Text = "Add a bridge.json...", .Width = 200, .Height = 29}
        Dim bNew As New Button With {.Text = "New project...", .Width = 200, .Height = 29}
        Dim bRem As New Button With {.Text = "Remove from this list", .Width = 200, .Height = 29}
        side.Controls.AddRange(New Control() {bOpen, bAdd, bNew, bRem})
        box.Controls.Add(_lv)
        box.Controls.Add(side)
        Controls.Add(box)

        AddHandler bOpen.Click, Sub(s, e) OpenSelected()
        AddHandler _lv.DoubleClick, Sub(s, e) OpenSelected()
        AddHandler bAdd.Click, Sub(s, e)
                                   Using d As New OpenFileDialog With {.Title = "Choose a bridge.json", .Filter = "bridge.json|*.json"}
                                       If d.ShowDialog(Me) = DialogResult.OK Then
                                           ProjectList.Add(d.FileName)
                                           FillProjects()
                                       End If
                                   End Using
                               End Sub
        AddHandler bNew.Click, Sub(s, e)
                                   Using d As New FolderBrowserDialog With {.Description = "Folder for the new project's bridge files (bridge.json, journal, undo log)"}
                                       If d.ShowDialog(Me) <> DialogResult.OK Then Return
                                       Dim made = NewProject(d.SelectedPath)
                                       FillProjects()
                                       SetStatus(made, False)
                                   End Using
                               End Sub
        AddHandler bRem.Click, Sub(s, e)
                                   If _lv.SelectedItems.Count = 0 Then Return
                                   Dim p = CStr(_lv.SelectedItems(0).Tag)
                                   If String.Equals(p, _cfgPath, StringComparison.OrdinalIgnoreCase) Then
                                       SetStatus("That is this window's project; it stays in the list.", True)
                                       Return
                                   End If
                                   ProjectList.Remove(p)
                                   FillProjects()
                               End Sub
    End Sub

    ' Writes a starting bridge.json (locked: no tag writes until someone edits it) in the folder, on its own MCP port.
    Public Function NewProject(folder As String) As String
        Return ProjectList.CreateProject(folder)
    End Function

    Private Sub OpenSelected()
        If _lv.SelectedItems.Count = 0 Then Return
        Dim p = CStr(_lv.SelectedItems(0).Tag)
        If String.Equals(p, _cfgPath, StringComparison.OrdinalIgnoreCase) Then
            SetStatus("That project is this window.", False)
            Return
        End If
        If Not IO.File.Exists(p) Then
            SetStatus("File not found: " & p, True)
            Return
        End If
        Try
            Process.Start(New ProcessStartInfo(Application.ExecutablePath, """" & p & """") With {.UseShellExecute = False})
        Catch ex As Exception
            SetStatus("Could not start: " & ex.Message, True)
        End Try
    End Sub

    Public Sub FillProjects()
        _lv.BeginUpdate()
        _lv.Items.Clear()
        For Each p In ProjectList.Load()
            Dim name = IO.Path.GetFileName(IO.Path.GetDirectoryName(p))
            Dim target = "?"
            Dim writes = "?"
            Try
                If IO.File.Exists(p) Then
                    Dim c = BridgeConfig.LoadRaw(p)
                    target = If(c.Emulator.Enabled, "emulator", "PLC " & c.Plc.Gateway) & If(c.Mcp.Enabled, ", MCP " & c.Mcp.Port.ToString(), "")
                    writes = c.Mode & If(c.Studio5000.AllowOnline, ", online", "")
                Else
                    target = "(file missing)"
                End If
            Catch ex As Exception
                target = "(cannot read)"
            End Try
            Dim it As New ListViewItem(New String() {name, target, writes, p})
            it.Tag = p
            If String.Equals(p, _cfgPath, StringComparison.OrdinalIgnoreCase) Then
                it.Font = New Font(_lv.Font, FontStyle.Bold)
                it.SubItems(0).Text = name & "  (this window)"
            End If
            _lv.Items.Add(it)
        Next
        _lv.EndUpdate()
    End Sub

    Public ReadOnly Property ProjectCount As Integer
        Get
            Return _lv.Items.Count
        End Get
    End Property

    ' ---------------- editor ----------------
    Private Sub AddField(grid As TableLayoutPanel, ByRef row As Integer, caption As String, key As String, c As Control)
        ' two caption/control pairs side by side, nine rows each
        Dim pair = row \ 9
        Dim line = row Mod 9
        grid.Controls.Add(New Label With {.Text = caption, .AutoSize = False, .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.MiddleLeft}, pair * 2, line)
        c.Dock = DockStyle.Fill
        grid.Controls.Add(c, pair * 2 + 1, line)
        _f(key) = c
        row += 1
    End Sub

    Private Shared Function Num(min As Integer, max As Integer) As NumericUpDown
        Return New NumericUpDown With {.Minimum = min, .Maximum = max}
    End Function

    Private Sub BuildEditor()
        Dim box As New GroupBox With {.Text = "Settings of this project  -  " & _cfgPath, .Dock = DockStyle.Fill, .Padding = New Padding(8)}

        Dim grid As New TableLayoutPanel With {.Dock = DockStyle.Left, .Width = 740, .ColumnCount = 4, .RowCount = 10, .AutoScroll = True}
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 208))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 150))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 222))
        grid.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 150))
        For i = 0 To 8
            grid.RowStyles.Add(New RowStyle(SizeType.Absolute, 27))
        Next
        grid.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
        Dim mode As New ComboBox With {.DropDownStyle = ComboBoxStyle.DropDownList}
        mode.Items.AddRange(New Object() {"locked", "open"})
        Dim r = 0
        AddField(grid, r, "PLC address", "gateway", New TextBox())
        AddField(grid, r, "PLC path (backplane,slot)", "path", New TextBox())
        AddField(grid, r, "Emulator instead of a PLC", "emu", New CheckBox())
        AddField(grid, r, "Emulator export (L5X)", "emuL5x", New TextBox())
        AddField(grid, r, "Project export (offline tools)", "projL5x", New TextBox())
        AddField(grid, r, "Tag writes", "mode", mode)
        AddField(grid, r, "Writes need the PLC armed", "requireArmed", New CheckBox())
        AddField(grid, r, "Armed tag", "armTag", New TextBox())
        AddField(grid, r, "Writes need a lease", "requireLease", New CheckBox())
        AddField(grid, r, "Heartbeat tag", "heartbeatTag", New TextBox())
        AddField(grid, r, "Lease lapses after (s), no call", "leaseTtlS", Num(5, 3600))
        AddField(grid, r, "MCP endpoint", "mcp", New CheckBox())
        AddField(grid, r, "MCP port", "mcpPort", Num(1, 65535))
        AddField(grid, r, "Online tools (download, mode)", "allowOnline", New CheckBox())
        AddField(grid, r, "Approval dialog waits (s)", "approvalS", Num(10, 300))
        AddField(grid, r, "Machine permit tag", "permitTag", New TextBox())
        AddField(grid, r, "HMI file (.MER or app folder)", "hmiFile", New TextBox())
        AddField(grid, r, "HMI schema folder", "hmiSchema", New TextBox())

        Dim rightPane As New TableLayoutPanel With {.Dock = DockStyle.Fill, .ColumnCount = 1, .RowCount = 4, .Padding = New Padding(10, 0, 0, 0)}
        rightPane.RowStyles.Add(New RowStyle(SizeType.Absolute, 22))
        rightPane.RowStyles.Add(New RowStyle(SizeType.Percent, 65))
        rightPane.RowStyles.Add(New RowStyle(SizeType.Absolute, 22))
        rightPane.RowStyles.Add(New RowStyle(SizeType.Percent, 35))
        For Each t In New TextBox() {_block, _allow}
            t.Multiline = True
            t.ScrollBars = ScrollBars.Vertical
            t.WordWrap = False
            t.Font = New Font("Consolas", 9.0F)
            t.Dock = DockStyle.Fill
        Next
        rightPane.Controls.Add(New Label With {.Text = "Never written (one regular expression per line)", .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.BottomLeft}, 0, 0)
        rightPane.Controls.Add(_block, 0, 1)
        rightPane.Controls.Add(New Label With {.Text = "Writable in locked mode (one per line)", .Dock = DockStyle.Fill, .TextAlign = ContentAlignment.BottomLeft}, 0, 2)
        rightPane.Controls.Add(_allow, 0, 3)

        Dim bar As New FlowLayoutPanel With {.Dock = DockStyle.Bottom, .Height = 38}
        Dim bSave As New Button With {.Text = "Save to bridge.json", .AutoSize = True, .Height = 28}
        Dim bReload As New Button With {.Text = "Reload from file", .AutoSize = True, .Height = 28}
        Dim bRestart As New Button With {.Text = "Restart the bridge", .AutoSize = True, .Height = 28}
        _status.AutoSize = True
        _status.Margin = New Padding(10, 8, 0, 0)
        bar.Controls.AddRange(New Control() {bSave, bReload, bRestart, _status})
        AddHandler bSave.Click, Sub(s, e)
                                    Dim err = SaveTo(_cfgPath, True)
                                    If err Is Nothing Then
                                        SetStatus("Saved (the old file is bridge.json.bak). The running bridge still uses its old settings: restart it.", False)
                                        FillProjects()
                                    ElseIf err <> "" Then
                                        SetStatus(err, True)
                                    End If
                                End Sub
        AddHandler bReload.Click, Sub(s, e)
                                      Try
                                          LoadIntoControls(BridgeConfig.LoadRaw(_cfgPath))
                                          SetStatus("Reloaded from the file.", False)
                                      Catch ex As Exception
                                          SetStatus("Could not read the file: " & ex.Message, True)
                                      End Try
                                  End Sub
        AddHandler bRestart.Click, Sub(s, e)
                                       If MessageBox.Show(Me, "Restart the bridge?" & vbCrLf & vbCrLf & "Agents lose their connection, any lease is dropped and the PLC disarms. The window opens again with the settings in bridge.json.",
                                                          "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) = DialogResult.Yes Then _restart()
                                   End Sub

        box.Controls.Add(rightPane)
        box.Controls.Add(grid)
        box.Controls.Add(bar)
        Controls.Add(box)
        box.BringToFront()
    End Sub

    Private Sub SetStatus(text As String, bad As Boolean)
        _status.Text = text
        _status.ForeColor = If(bad, Color.FromArgb(178, 34, 34), Color.FromArgb(0, 128, 0))
    End Sub

    Private Function Tx(key As String) As String
        Return _f(key).Text.Trim()
    End Function

    Private Function Ck(key As String) As Boolean
        Return DirectCast(_f(key), CheckBox).Checked
    End Function

    Private Function Nm(key As String) As Integer
        Return CInt(DirectCast(_f(key), NumericUpDown).Value)
    End Function

    Private Shared Sub SetNum(c As Control, v As Integer)
        Dim n = DirectCast(c, NumericUpDown)
        n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, v))
    End Sub

    Public Sub LoadIntoControls(c As BridgeConfig)
        _f("gateway").Text = c.Plc.Gateway
        _f("path").Text = c.Plc.Path
        DirectCast(_f("emu"), CheckBox).Checked = c.Emulator.Enabled
        _f("emuL5x").Text = c.Emulator.L5x
        _f("projL5x").Text = c.Project.L5x
        DirectCast(_f("mode"), ComboBox).SelectedItem = If(String.Equals(c.Mode, "open", StringComparison.OrdinalIgnoreCase), "open", "locked")
        DirectCast(_f("requireArmed"), CheckBox).Checked = c.RequireArmed
        _f("armTag").Text = c.ArmTag
        DirectCast(_f("requireLease"), CheckBox).Checked = c.RequireLease
        _f("heartbeatTag").Text = c.HeartbeatTag
        SetNum(_f("leaseTtlS"), c.LeaseTtlS)
        DirectCast(_f("mcp"), CheckBox).Checked = c.Mcp.Enabled
        SetNum(_f("mcpPort"), c.Mcp.Port)
        DirectCast(_f("allowOnline"), CheckBox).Checked = c.Studio5000.AllowOnline
        SetNum(_f("approvalS"), c.Studio5000.ApprovalTimeoutS)
        _f("permitTag").Text = c.Studio5000.PermitTag
        _f("hmiFile").Text = c.Hmi.File
        _f("hmiSchema").Text = c.Hmi.SchemaDir
        _block.Text = String.Join(vbCrLf, c.Blocklist)
        _allow.Text = String.Join(vbCrLf, c.LockedAllow)
    End Sub

    Private Shared Function Lines(text As String) As List(Of String)
        Return text.Split(New String() {vbCrLf, vbLf}, StringSplitOptions.None).Select(Function(x) x.Trim()).Where(Function(x) x <> "").ToList()
    End Function

    ' Puts the controls into c. Returns what is wrong, or Nothing.
    Private Function ReadFromControls(c As BridgeConfig) As String
        If Not Ck("emu") AndAlso Tx("gateway") = "" Then Return "PLC address is empty."
        If Ck("emu") AndAlso Tx("emuL5x") = "" Then Return "The emulator needs an L5X export."
        If Tx("armTag") = "" OrElse Tx("heartbeatTag") = "" Then Return "Armed tag and heartbeat tag cannot be empty."
        Dim bl = Lines(_block.Text)
        Dim al = Lines(_allow.Text)
        For Each rx In bl.Concat(al)
            Try
                Dim probe As New System.Text.RegularExpressions.Regex(rx)
            Catch ex As Exception
                Return "Not a valid regular expression: " & rx & "  (" & ex.Message & ")"
            End Try
        Next
        c.Plc.Gateway = Tx("gateway")
        c.Plc.Path = Tx("path")
        c.Emulator.Enabled = Ck("emu")
        c.Emulator.L5x = Tx("emuL5x")
        c.Project.L5x = Tx("projL5x")
        c.Mode = CStr(DirectCast(_f("mode"), ComboBox).SelectedItem)
        c.RequireArmed = Ck("requireArmed")
        c.ArmTag = Tx("armTag")
        c.RequireLease = Ck("requireLease")
        c.HeartbeatTag = Tx("heartbeatTag")
        c.LeaseTtlS = Nm("leaseTtlS")
        If c.LeaseMaxS < c.LeaseTtlS Then c.LeaseMaxS = c.LeaseTtlS
        c.Mcp.Enabled = Ck("mcp")
        c.Mcp.Port = Nm("mcpPort")
        c.Studio5000.AllowOnline = Ck("allowOnline")
        c.Studio5000.ApprovalTimeoutS = Nm("approvalS")
        c.Studio5000.PermitTag = Tx("permitTag")
        c.Hmi.File = Tx("hmiFile")
        c.Hmi.SchemaDir = Tx("hmiSchema")
        c.Blocklist = bl
        c.LockedAllow = al
        Return Nothing
    End Function

    ' What a save would loosen, compared with the file as it is now.
    Private Shared Function Loosened(was As BridgeConfig, nw As BridgeConfig) As List(Of String)
        Dim w As New List(Of String)
        If nw.Studio5000.AllowOnline AndAlso Not was.Studio5000.AllowOnline Then w.Add("Online tools ON: the agent can ask for a download or a mode change (each still needs a person).")
        If nw.Mode = "open" AndAlso was.Mode <> "open" Then w.Add("Tag writes OPEN: any tag not on the never-written list can be written.")
        If was.RequireArmed AndAlso Not nw.RequireArmed Then w.Add("Writes no longer need the PLC armed.")
        If was.RequireLease AndAlso Not nw.RequireLease Then w.Add("Writes no longer need a lease (no heartbeat watchdog).")
        If nw.Studio5000.PermitTag = "" AndAlso was.Studio5000.PermitTag <> "" Then w.Add("Machine permit tag removed: nobody at the machine confirms a download.")
        For Each p In was.Blocklist
            If Not nw.Blocklist.Contains(p) Then w.Add("Removed from the never-written list: " & p)
        Next
        For Each p In New BridgeConfig().Blocklist
            If Not nw.Blocklist.Contains(p) AndAlso Not was.Blocklist.Contains(p) Then w.Add("Standard protection still missing from the never-written list: " & p)
        Next
        Return w
    End Function

    ' Writes the controls to a bridge.json. Nothing = saved; "" = the person said no; anything else = what is wrong.
    Public Function SaveTo(target As String, ask As Boolean) As String
        Dim was As BridgeConfig
        Dim c As BridgeConfig
        Try
            was = BridgeConfig.LoadRaw(_cfgPath)
            c = BridgeConfig.LoadRaw(_cfgPath)
        Catch ex As Exception
            Return "Could not read " & _cfgPath & ": " & ex.Message
        End Try
        Dim err = ReadFromControls(c)
        If err IsNot Nothing Then Return err
        Dim w = Loosened(was, c)
        If ask AndAlso w.Count > 0 Then
            If MessageBox.Show(Me, "This change makes the bridge less strict:" & vbCrLf & vbCrLf & "  - " & String.Join(vbCrLf & "  - ", w) & vbCrLf & vbCrLf & "Save it?",
                               "PlcBridge", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return ""
        End If
        Try
            If IO.File.Exists(target) Then IO.File.Copy(target, target & ".bak", True)
            IO.File.WriteAllText(target, c.Render())
        Catch ex As Exception
            Return "Could not write " & target & ": " & ex.Message
        End Try
        If String.Equals(target, _cfgPath, StringComparison.OrdinalIgnoreCase) Then
            _b.Journal("operator (window)", "config", "bridge.json saved from the window" & If(w.Count > 0, ". Less strict: " & String.Join(" | ", w), ""))
        End If
        Return Nothing
    End Function

    ' Used by --selftest: exercises the editor and the project list without touching the real files.
    Public Function SelfTest(dir As String) As List(Of String)
        Dim res As New List(Of String)
        Try
            Dim copy = IO.Path.Combine(dir, "settings_copy.json")
            If IO.File.Exists(copy) Then IO.File.Delete(copy)
            Dim err = SaveTo(copy, False)
            res.Add(If(err Is Nothing, "PASS", "FAIL") & "  settings: save a copy  " & If(err, ""))
            If err Is Nothing Then
                Dim same = BridgeConfig.LoadRaw(copy).Render() = BridgeConfig.LoadRaw(_cfgPath).Render()
                res.Add(If(same, "PASS", "FAIL") & "  settings: unchanged controls give the same settings as the file")
                Dim portBox = DirectCast(_f("mcpPort"), NumericUpDown)
                Dim oldPort = portBox.Value
                portBox.Value = 9911
                DirectCast(_f("allowOnline"), CheckBox).Checked = Not DirectCast(_f("allowOnline"), CheckBox).Checked
                err = SaveTo(copy, False)
                Dim c2 = BridgeConfig.LoadRaw(copy)
                Dim real = BridgeConfig.LoadRaw(_cfgPath)
                res.Add(If(err Is Nothing AndAlso c2.Mcp.Port = 9911 AndAlso c2.Studio5000.AllowOnline <> real.Studio5000.AllowOnline, "PASS", "FAIL") & "  settings: an edit reaches the saved copy")
                res.Add(If(real.Mcp.Port <> 9911, "PASS", "FAIL") & "  settings: the real bridge.json was not touched")
                res.Add(If(IO.File.Exists(copy & ".bak"), "PASS", "FAIL") & "  settings: .bak written on overwrite")
                _block.Text = _block.Text & vbCrLf & "(unclosed"
                err = SaveTo(copy, False)
                res.Add(If(err IsNot Nothing AndAlso err.StartsWith("Not a valid regular expression"), "PASS", "FAIL") & "  settings: a bad regular expression is refused")
                LoadIntoControls(real)
                res.Add(If(portBox.Value = oldPort, "PASS", "FAIL") & "  settings: reload puts the controls back")
            End If
            Dim before = ProjectList.Load().Count
            Dim sub1 = IO.Path.Combine(dir, "newproj")
            If IO.Directory.Exists(sub1) Then IO.Directory.Delete(sub1, True)
            IO.Directory.CreateDirectory(sub1)
            Dim msg = NewProject(sub1)
            FillProjects()
            Dim made = IO.Path.Combine(sub1, "bridge.json")
            Dim okNew = IO.File.Exists(made) AndAlso BridgeConfig.LoadRaw(made).Mode = "locked" AndAlso ProjectList.Load().Count = before + 1 AndAlso _lv.Items.Count = before + 1
            res.Add(If(okNew, "PASS", "FAIL") & "  projects: New project writes a locked bridge.json and lists it  (" & msg & ")")
            Dim real2 = BridgeConfig.LoadRaw(_cfgPath)
            res.Add(If(BridgeConfig.LoadRaw(made).Mcp.Port <> real2.Mcp.Port, "PASS", "FAIL") & "  projects: the new project gets its own MCP port")
            ProjectList.Remove(made)
            FillProjects()
            res.Add(If(_lv.Items.Count = before, "PASS", "FAIL") & "  projects: Remove takes it off the list")
        Catch ex As Exception
            res.Add("FAIL  settings/projects self-test threw: " & ex.Message)
        End Try
        Return res
    End Function
End Class
