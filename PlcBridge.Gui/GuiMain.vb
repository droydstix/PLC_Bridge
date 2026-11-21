Option Strict Off
Option Infer On

Imports System.Windows.Forms

' PlcBridge.Gui.exe [path\to\bridge.json] [--snapshot <file.png> [--exit]]
' --tab <n> opens on that tab; --gate-l5x <file> fills the New project tab and reads the export.
' --selftest <folder> runs the window's own check (tabs, note, write + revert, drop lease, approval dialog, tray, gate, settings),
'   writes selftest_gui.txt and pictures there and closes. --selftest-write <tag> <json value> names the tag the write + revert step uses (emulator only).
' --snapshot saves a picture of the window 5 s after start (for checking the layout unattended); --exit then closes it.
' Runs the same bridge as PlcBridge.exe (mailbox + MCP endpoint) inside a window. One or the other per bridge.json, not both.
Public Module GuiMain
    ' No project is known on this PC (first start of a copied PlcBridge folder): make one or open one. Nothing = give up.
    Private Function FirstRun() As String
        ' unattended check of this path: PLCBRIDGE_FIRSTRUN_NEW names the folder for the new project
        Dim auto = Environment.GetEnvironmentVariable("PLCBRIDGE_FIRSTRUN_NEW")
        If Not String.IsNullOrWhiteSpace(auto) Then
            IO.Directory.CreateDirectory(auto)
            ProjectList.CreateProject(auto)
            Return IO.Path.Combine(auto, "bridge.json")
        End If
        Dim r = MessageBox.Show("No PlcBridge project is set up on this PC yet." & vbCrLf & vbCrLf &
                                "Yes  =  create a new project. You pick a folder; it starts locked (no tag writes) and you set the PLC address in the window." & vbCrLf & vbCrLf &
                                "No  =  open an existing project's bridge.json.",
                                "PlcBridge", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question)
        If r = DialogResult.Yes Then
            Using fb As New FolderBrowserDialog With {.Description = "Folder for the new PlcBridge project (one folder per machine)", .UseDescriptionForTitle = True, .ShowNewFolderButton = True}
                If fb.ShowDialog() <> DialogResult.OK Then Return Nothing
                ProjectList.CreateProject(fb.SelectedPath)
                Return IO.Path.Combine(fb.SelectedPath, "bridge.json")
            End Using
        ElseIf r = DialogResult.No Then
            Using dlg As New OpenFileDialog With {.Title = "PlcBridge: choose a project's bridge.json", .Filter = "bridge.json|bridge.json|JSON files|*.json"}
                If dlg.ShowDialog() <> DialogResult.OK Then Return Nothing
                Return dlg.FileName
            End Using
        End If
        Return Nothing
    End Function

    <STAThread>
    Public Sub Main(args As String())
        Application.SetHighDpiMode(HighDpiMode.SystemAware)
        Application.EnableVisualStyles()
        Application.SetCompatibleTextRenderingDefault(False)

        Dim snapshot As String = Nothing
        Dim exitAfter = False
        Dim snapTab = -1
        Dim snapL5x As String = Nothing
        Dim closeAfter = 0
        Dim selfDir As String = Nothing
        Dim selfTag As String = Nothing
        Dim selfVal As String = Nothing
        Dim rest As New List(Of String)
        For i = 0 To args.Length - 1
            If args(i) = "--snapshot" AndAlso i + 1 < args.Length Then
                snapshot = args(i + 1)
                i += 1
            ElseIf args(i) = "--tab" AndAlso i + 1 < args.Length Then
                Integer.TryParse(args(i + 1), snapTab)
                i += 1
            ElseIf args(i) = "--gate-l5x" AndAlso i + 1 < args.Length Then
                snapL5x = args(i + 1)
                i += 1
            ElseIf args(i) = "--selftest" AndAlso i + 1 < args.Length Then
                selfDir = args(i + 1)
                i += 1
            ElseIf args(i) = "--selftest-write" AndAlso i + 2 < args.Length Then
                selfTag = args(i + 1)
                selfVal = args(i + 2)
                i += 2
            ElseIf args(i) = "--close-after" AndAlso i + 1 < args.Length Then
                Integer.TryParse(args(i + 1), closeAfter)
                i += 1
            ElseIf args(i) = "--exit" Then
                exitAfter = True
            Else
                rest.Add(args(i))
            End If
        Next
        Dim cfgPath As String = If(rest.Count > 0, rest(0), Nothing)
        If cfgPath Is Nothing Then
            ' Started without a project (taskbar pin, double-click on the exe): a bridge.json beside the exe,
            ' else the project used last time, else the first known one.
            Dim beside = IO.Path.Combine(AppContext.BaseDirectory, "bridge.json")
            If IO.File.Exists(beside) Then
                cfgPath = beside
            Else
                cfgPath = ProjectList.LastUsed()
                If cfgPath Is Nothing Then cfgPath = ProjectList.Load().FirstOrDefault(Function(p) IO.File.Exists(p))
            End If
        End If
        If cfgPath Is Nothing OrElse Not IO.File.Exists(cfgPath) Then
            cfgPath = FirstRun()
            If cfgPath Is Nothing Then Return
        End If
        cfgPath = IO.Path.GetFullPath(cfgPath)

        ' one bridge per bridge.json on this PC
        Dim mutexName = "PlcBridge_" & Convert.ToHexString(Security.Cryptography.SHA1.HashData(Text.Encoding.UTF8.GetBytes(cfgPath.ToLowerInvariant())))
        Dim createdNew As Boolean
        Using mtx As New Threading.Mutex(True, mutexName, createdNew)
            _mtx = mtx
            If Not createdNew Then
                MessageBox.Show("PlcBridge is already open for" & vbCrLf & cfgPath, "PlcBridge", MessageBoxButtons.OK, MessageBoxIcon.Information)
                Return
            End If
            Dim cfg As BridgeConfig
            Dim b As Bridge
            Try
                cfg = BridgeConfig.Load(cfgPath)
                ProjectList.SetLastUsed(cfgPath)
                b = New Bridge(cfg)
            Catch ex As Exception
                MessageBox.Show("Could not start with " & cfgPath & vbCrLf & vbCrLf & ex.Message, "PlcBridge", MessageBoxButtons.OK, MessageBoxIcon.Error)
                Return
            End Try
            Dim mcp As McpServer = Nothing
            Dim mcpError As String = Nothing
            If cfg.Mcp.Enabled Then
                mcp = New McpServer(b, cfg.Mcp)
                Try
                    mcp.Start()
                Catch ex As Exception
                    mcpError = "MCP endpoint did not start on port " & cfg.Mcp.Port.ToString() & ": " & ex.Message
                    b.Log(mcpError)
                    mcp = Nothing
                End Try
            End If
            Dim win As New MainForm(b, cfg, cfgPath, mcp, mcpError) With {.SnapshotPath = snapshot, .ExitAfterSnapshot = exitAfter, .SnapshotTab = snapTab, .SnapshotL5x = snapL5x,
                                                                         .SelfTestDir = selfDir, .SelfTestTag = selfTag, .SelfTestValue = selfVal, .CloseAfterS = closeAfter}
            Application.Run(win)
        End Using
        FinishAndExit()
    End Sub

    ' Set by the window when it closes in order to reopen (restart, or switch to another project).
    Public NextCfg As String = Nothing
    Private _finished As Integer = 0

    ' Starts the next window if one was asked for, then ends this program for certain.
    ' Called when the window has closed, and by the window's guard if a clean stop hangs.
    Public Sub FinishAndExit()
        If Threading.Interlocked.Exchange(_finished, 1) = 0 Then
            If NextCfg IsNot Nothing Then
                Try
                    ' PLCBRIDGE_SWITCH_ARGS: extra switches for the window that opens next (used by the self-test only)
                    Dim extra = Environment.GetEnvironmentVariable("PLCBRIDGE_SWITCH_ARGS")
                    ' the next window must not find this one still holding the project
                    If _mtx IsNot Nothing Then
                        Try
                            _mtx.Dispose()
                        Catch
                        End Try
                    End If
                    Process.Start(New ProcessStartInfo(Application.ExecutablePath, """" & NextCfg & """" & If(String.IsNullOrWhiteSpace(extra), "", " " & extra)) With {.UseShellExecute = False})
                Catch
                End Try
            End If
        Else
            Threading.Thread.Sleep(3000)   ' the other caller is starting the next window; let it finish
        End If
        Environment.Exit(0)
    End Sub

    Private _mtx As Threading.Mutex = Nothing
End Module
