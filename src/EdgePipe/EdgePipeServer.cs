using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

public sealed class EdgePipeServer
{
    private readonly int _port;
    private readonly string _token;
    private readonly string _logPath;
    private readonly TcpListener _listener;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending =
        new ConcurrentDictionary<string, TaskCompletionSource<string>>();
    private readonly object _wsLock = new object();
    private readonly object _logLock = new object();

    private TcpClient _wsClient;
    private NetworkStream _wsStream;
    private string _extId = "";
    private DateTime _lastHeartbeatUtc = DateTime.MinValue;

    public EdgePipeServer(int port, string token, string logPath)
    {
        _port = port;
        _token = token;
        _logPath = logPath;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    private static JavaScriptSerializer NewJson()
    {
        return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
    }

    private void Log(string msg)
    {
        string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg;
        Console.WriteLine(line);
        lock (_logLock)
        {
            try { File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
        }
    }

    public void Start()
    {
        _listener.Start();
        Log("EdgePipe Bridge listening on http://127.0.0.1:" + _port);
        while (true)
        {
            TcpClient client = _listener.AcceptTcpClient();
            Task.Run(() => HandleClient(client));
        }
    }

    private void HandleClient(TcpClient client)
    {
        bool keepOpen = false;
        try
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            string headerText = ReadHttpHeaders(stream);
            if (string.IsNullOrEmpty(headerText)) return;

            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return;

            string method = reqLine[0].ToUpperInvariant();
            string rawTarget = reqLine[1];
            string path = rawTarget;
            string query = "";
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx >= 0)
            {
                path = rawTarget.Substring(0, qIdx);
                query = rawTarget.Substring(qIdx + 1);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                }
            }

            if (method == "GET" && path == "/ws")
            {
                keepOpen = HandleWebSocketUpgrade(client, stream, query, headers);
                return;
            }

            if (method == "GET" && path == "/health")
            {
                bool connected;
                string extId;
                DateTime hb;
                lock (_wsLock)
                {
                    connected = _wsClient != null && _wsClient.Connected;
                    extId = _extId;
                    hb = _lastHeartbeatUtc;
                }
                var payload = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "port", _port },
                    { "extensionConnected", connected },
                    { "extensionId", extId },
                    { "lastHeartbeatUtc", hb == DateTime.MinValue ? null : hb.ToString("o") }
                };
                WriteHttpJson(stream, 200, NewJson().Serialize(payload));
                return;
            }

            if (method == "POST" && path == "/cmd")
            {
                string hdrToken = headers.ContainsKey("X-EdgePipe-Token") ? headers["X-EdgePipe-Token"] : "";
                if (!string.Equals(hdrToken, _token, StringComparison.Ordinal))
                {
                    WriteHttpJson(stream, 401, "{\"ok\":false,\"error\":\"Unauthorized\"}");
                    return;
                }

                int contentLen = 0;
                if (headers.ContainsKey("Content-Length")) int.TryParse(headers["Content-Length"], out contentLen);
                byte[] bodyBytes = ReadExact(stream, contentLen);
                string bodyText = Encoding.UTF8.GetString(bodyBytes);
                HandleCommandRequest(stream, bodyText);
                return;
            }

            WriteHttpJson(stream, 404, "{\"ok\":false,\"error\":\"Not found\"}");
        }
        catch (Exception ex)
        {
            Log("HandleClient error: " + ex.ToString());
        }
        finally
        {
            if (!keepOpen)
            {
                try { client.Close(); } catch { }
            }
        }
    }

    private bool HandleWebSocketUpgrade(TcpClient client, NetworkStream stream, string query, Dictionary<string, string> headers)
    {
        var q = ParseQuery(query);
        string tok = q.ContainsKey("token") ? q["token"] : "";
        string origin = headers.ContainsKey("Origin") ? headers["Origin"] : "";
        string wsKey = headers.ContainsKey("Sec-WebSocket-Key") ? headers["Sec-WebSocket-Key"] : "";

        if (!string.Equals(tok, _token, StringComparison.Ordinal) ||
            !origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(wsKey))
        {
            Log("Forbidden WS upgrade: origin=" + origin);
            WriteHttpJson(stream, 403, "{\"ok\":false,\"error\":\"Forbidden WS upgrade\"}");
            return false;
        }

        string accept;
        using (SHA1 sha1 = SHA1.Create())
        {
            byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            accept = Convert.ToBase64String(hash);
        }

        string resp = "HTTP/1.1 101 Switching Protocols\r\n"
            + "Upgrade: websocket\r\n"
            + "Connection: Upgrade\r\n"
            + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
        byte[] respBytes = Encoding.ASCII.GetBytes(resp);
        stream.Write(respBytes, 0, respBytes.Length);
        stream.Flush();

        string extId = q.ContainsKey("extId") ? q["extId"] : "";
        lock (_wsLock)
        {
            if (_wsClient != null)
            {
                try { _wsClient.Close(); } catch { }
            }
            _wsClient = client;
            _wsStream = stream;
            _extId = extId;
            _lastHeartbeatUtc = DateTime.UtcNow;
        }
        Log("WS connected: extId=" + extId);

        Task.Run(() => ReadWebSocketLoop(client, stream));
        return true;
    }

    private void ReadWebSocketLoop(TcpClient client, NetworkStream stream)
    {
        try
        {
            while (client.Connected)
            {
                int opcode;
                byte[] payload = ReadWsFrame(stream, out opcode);
                if (payload == null)
                {
                    Log("WS EOF");
                    break;
                }
                Log("WS RX opcode=" + opcode + " len=" + payload.Length);
                if (opcode == 0x8) break;
                if (opcode == 0x9)
                {
                    SendWsFrame(stream, 0xA, payload);
                    continue;
                }
                if (opcode == 0x1)
                {
                    string text = Encoding.UTF8.GetString(payload);
                    OnExtensionMessage(stream, text);
                }
            }
        }
        catch (Exception ex)
        {
            Log("WS loop error: " + ex.Message);
        }
        finally
        {
            lock (_wsLock)
            {
                if (_wsClient == client)
                {
                    _wsClient = null;
                    _wsStream = null;
                }
            }
            try { client.Close(); } catch { }
            Log("WS disconnected");
        }
    }

    private void OnExtensionMessage(NetworkStream stream, string text)
    {
        Log("WS RX text: " + (text.Length > 200 ? text.Substring(0, 200) + "..." : text));
        var obj = NewJson().Deserialize<Dictionary<string, object>>(text);
        if (obj == null) return;

        string type = obj.ContainsKey("type") && obj["type"] != null ? obj["type"].ToString() : "";
        if (type == "ping" || type == "hello")
        {
            lock (_wsLock)
            {
                _lastHeartbeatUtc = DateTime.UtcNow;
                if (obj.ContainsKey("extId") && obj["extId"] != null) _extId = obj["extId"].ToString();
            }
            if (type == "ping")
            {
                SendWsText(stream, "{\"type\":\"pong\"}");
            }
            return;
        }

        if (obj.ContainsKey("id") && obj["id"] != null)
        {
            string id = obj["id"].ToString();
            TaskCompletionSource<string> tcs;
            if (_pending.TryRemove(id, out tcs))
            {
                tcs.TrySetResult(text);
            }
        }
    }

    private void HandleCommandRequest(NetworkStream httpStream, string bodyText)
    {
        var json = NewJson();
        var req = json.Deserialize<Dictionary<string, object>>(bodyText);
        if (req == null || !req.ContainsKey("action"))
        {
            WriteHttpJson(httpStream, 400, "{\"ok\":false,\"error\":\"Missing action\"}");
            return;
        }

        NetworkStream wsStream;
        lock (_wsLock)
        {
            wsStream = (_wsClient != null && _wsClient.Connected) ? _wsStream : null;
        }
        if (wsStream == null)
        {
            WriteHttpJson(httpStream, 503, "{\"ok\":false,\"error\":\"Edge extension is not connected.\"}");
            return;
        }

        string id = Guid.NewGuid().ToString("N");
        int timeoutMs = 45000;
        if (req.ContainsKey("timeoutMs") && req["timeoutMs"] != null)
        {
            int parsed;
            if (int.TryParse(req["timeoutMs"].ToString(), out parsed) && parsed >= 1000 && parsed <= 180000) timeoutMs = parsed;
        }

        var forward = new Dictionary<string, object>
        {
            { "id", id },
            { "action", req["action"] },
            { "params", req.ContainsKey("params") && req["params"] != null ? req["params"] : new Dictionary<string, object>() }
        };

        var tcs = new TaskCompletionSource<string>();
        _pending[id] = tcs;
        try
        {
            string wire = json.Serialize(forward);
            Log("WS TX cmd: " + wire);
            SendWsText(wsStream, wire);
            if (tcs.Task.Wait(timeoutMs))
            {
                WriteHttpJson(httpStream, 200, tcs.Task.Result);
            }
            else
            {
                TaskCompletionSource<string> removed;
                _pending.TryRemove(id, out removed);
                Log("CMD timeout id=" + id);
                WriteHttpJson(httpStream, 504, "{\"ok\":false,\"error\":\"Timed out waiting for Edge extension response.\"}");
            }
        }
        catch (Exception ex)
        {
            TaskCompletionSource<string> removed;
            _pending.TryRemove(id, out removed);
            Log("CMD error: " + ex.Message);
            WriteHttpJson(httpStream, 502, json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }));
        }
    }

    private void SendWsText(NetworkStream stream, string text)
    {
        SendWsFrame(stream, 0x1, Encoding.UTF8.GetBytes(text));
    }

    private void SendWsFrame(NetworkStream stream, int opcode, byte[] payload)
    {
        lock (_wsLock)
        {
            using (var ms = new MemoryStream())
            {
                ms.WriteByte((byte)(0x80 | (opcode & 0x0F)));
                if (payload.Length < 126)
                {
                    ms.WriteByte((byte)payload.Length);
                }
                else if (payload.Length <= 65535)
                {
                    ms.WriteByte(126);
                    ms.WriteByte((byte)((payload.Length >> 8) & 0xFF));
                    ms.WriteByte((byte)(payload.Length & 0xFF));
                }
                else
                {
                    ms.WriteByte(127);
                    ulong len = (ulong)payload.Length;
                    for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((len >> (8 * i)) & 0xFF));
                }
                ms.Write(payload, 0, payload.Length);
                byte[] frame = ms.ToArray();
                stream.Write(frame, 0, frame.Length);
                stream.Flush();
            }
        }
    }

    private static byte[] ReadWsFrame(NetworkStream stream, out int opcode)
    {
        opcode = -1;
        int b1 = stream.ReadByte();
        if (b1 < 0) return null;
        int b2 = stream.ReadByte();
        if (b2 < 0) return null;

        opcode = b1 & 0x0F;
        bool masked = (b2 & 0x80) != 0;
        long len = b2 & 0x7F;
        if (len == 126)
        {
            byte[] ext = ReadExact(stream, 2);
            len = (ext[0] << 8) | ext[1];
        }
        else if (len == 127)
        {
            byte[] ext = ReadExact(stream, 8);
            len = 0;
            for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
        }

        byte[] maskKey = masked ? ReadExact(stream, 4) : null;
        byte[] data = ReadExact(stream, (int)len);
        if (masked && maskKey != null)
        {
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(data[i] ^ maskKey[i % 4]);
        }
        return data;
    }

    private static string ReadHttpHeaders(NetworkStream stream)
    {
        var ms = new MemoryStream();
        int match = 0;
        byte[] endSeq = { 13, 10, 13, 10 };
        while (ms.Length < 65536)
        {
            int b = stream.ReadByte();
            if (b < 0) break;
            ms.WriteByte((byte)b);
            if (b == endSeq[match])
            {
                match++;
                if (match == 4) return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length - 4);
            }
            else
            {
                match = (b == 13) ? 1 : 0;
            }
        }
        return "";
    }

    private static byte[] ReadExact(NetworkStream stream, int count)
    {
        byte[] buf = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = stream.Read(buf, offset, count - offset);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
        return buf;
    }

    private static void WriteHttpJson(NetworkStream stream, int statusCode, string json)
    {
        string reason = statusCode == 200 ? "OK" : (statusCode == 401 ? "Unauthorized" : (statusCode == 403 ? "Forbidden" : (statusCode == 503 ? "Service Unavailable" : "Error")));
        byte[] body = Encoding.UTF8.GetBytes(json);
        string hdr = "HTTP/1.1 " + statusCode + " " + reason + "\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + "Content-Length: " + body.Length + "\r\n"
            + "Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        stream.Write(hdrBytes, 0, hdrBytes.Length);
        stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return map;
        foreach (string part in query.Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                map[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1));
            }
        }
        return map;
    }
}