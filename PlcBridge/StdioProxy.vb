Option Strict Off
Option Infer On

Imports System.IO
Imports System.Net.Http
Imports System.Text
Imports System.Text.Json.Nodes

' PlcBridge.exe --mcp-stdio <url> [token]
' A stdio MCP server that only relays to a running bridge's HTTP endpoint. For MCP clients that start local servers as a
' program and talk over stdin/stdout (Claude Desktop). It holds no PLC connection and no state: the bridge it relays to
' applies every rule. One JSON-RPC message per line in, one per line out; nothing else is ever written to stdout.
Module StdioProxy
    Private Const VerKey As String = "io.modelcontextprotocol/protocolVersion"

    Public Function Run(url As String, token As String) As Integer
        Dim stdin As New StreamReader(Console.OpenStandardInput(), New UTF8Encoding(False))
        Dim stdout As New StreamWriter(Console.OpenStandardOutput(), New UTF8Encoding(False)) With {.AutoFlush = True, .NewLine = vbLf}
        Dim negotiated As String = Nothing
        Using http As New HttpClient() With {.Timeout = TimeSpan.FromMinutes(20)}
            While True
                Dim line = stdin.ReadLine()
                If line Is Nothing Then Exit While
                If line.Trim() = "" Then Continue While
                Dim node As JsonNode = Nothing
                Try
                    node = JsonNode.Parse(line)
                Catch ex As Exception
                    stdout.WriteLine(ErrorReply(Nothing, -32700, "parse error: " & ex.Message))
                    Continue While
                End Try
                If Not TypeOf node Is JsonObject Then
                    stdout.WriteLine(ErrorReply(Nothing, -32600, "one JSON-RPC object per line (batching is not supported)"))
                    Continue While
                End If
                Dim idNode = node("id")
                Dim method = If(node("method") Is Nothing, "", node("method").ToString())
                Dim reply = Forward(http, url, token, line, node, method, negotiated)
                If idNode Is Nothing Then Continue While        ' a notification gets no answer
                If reply Is Nothing Then reply = ErrorReply(idNode, -32000, "PlcBridge gave no answer")
                If method = "initialize" Then
                    Try
                        Dim v = JsonNode.Parse(reply)("result")("protocolVersion")
                        If v IsNot Nothing Then negotiated = v.ToString()
                    Catch
                    End Try
                End If
                stdout.WriteLine(reply)
            End While
        End Using
        Return 0
    End Function

    Private Function ErrorReply(idNode As JsonNode, code As Integer, message As String) As String
        Dim o As New JsonObject From {{"jsonrpc", "2.0"}}
        o("id") = If(idNode Is Nothing, Nothing, idNode.DeepClone())
        o("error") = New JsonObject From {{"code", code}, {"message", message}}
        Return o.ToJsonString()
    End Function

    Private Function Forward(http As HttpClient, url As String, token As String, line As String, node As JsonNode, method As String, negotiated As String) As String
        Dim idNode = node("id")
        Dim prm = TryCast(node("params"), JsonObject)
        Dim meta = If(prm Is Nothing, Nothing, TryCast(prm("_meta"), JsonObject))
        Dim metaVer As String = Nothing
        If meta IsNot Nothing AndAlso meta(VerKey) IsNot Nothing Then metaVer = meta(VerKey).ToString()
        ' The bridge may still be starting when the client starts us: give the first call a little time.
        Dim tries = If(method = "initialize", 15, 1)
        Dim lastErr = ""
        For attempt = 1 To tries
            Try
                Using rq As New HttpRequestMessage(HttpMethod.Post, url)
                    rq.Content = New StringContent(line, New UTF8Encoding(False), "application/json")
                    rq.Headers.TryAddWithoutValidation("Accept", "application/json")
                    If Not String.IsNullOrEmpty(token) Then rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " & token)
                    If metaVer IsNot Nothing Then
                        rq.Headers.TryAddWithoutValidation("MCP-Protocol-Version", metaVer)
                        rq.Headers.TryAddWithoutValidation("Mcp-Method", method)
                        If method = "tools/call" AndAlso prm IsNot Nothing AndAlso prm("name") IsNot Nothing Then
                            rq.Headers.TryAddWithoutValidation("Mcp-Name", "=?base64?" & Convert.ToBase64String(Encoding.UTF8.GetBytes(prm("name").ToString())) & "?=")
                        End If
                    ElseIf negotiated IsNot Nothing AndAlso method <> "initialize" Then
                        rq.Headers.TryAddWithoutValidation("MCP-Protocol-Version", negotiated)
                    End If
                    Using resp = http.Send(rq)
                        Dim body = New StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8).ReadToEnd()
                        If String.IsNullOrWhiteSpace(body) Then
                            If idNode Is Nothing Then Return Nothing
                            Return ErrorReply(idNode, -32000, "PlcBridge answered HTTP " & CInt(resp.StatusCode).ToString() & " with no body")
                        End If
                        Try
                            Return JsonNode.Parse(body).ToJsonString()      ' one line, whatever the bridge's formatting
                        Catch
                            Return ErrorReply(idNode, -32000, "PlcBridge answered HTTP " & CInt(resp.StatusCode).ToString() & ": " & body.Substring(0, Math.Min(200, body.Length)))
                        End Try
                    End Using
                End Using
            Catch ex As Exception
                lastErr = If(ex.InnerException IsNot Nothing, ex.InnerException.Message, ex.Message)
                If attempt < tries Then Threading.Thread.Sleep(1000)
            End Try
        Next
        Console.Error.WriteLine("PlcBridge stdio relay: " & url & " - " & lastErr)
        If idNode Is Nothing Then Return Nothing
        Return ErrorReply(idNode, -32000, "PlcBridge is not running at " & url & " (" & lastErr & "). Start the PlcBridge window for this project, then try again.")
    End Function
End Module
