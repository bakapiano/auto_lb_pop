using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PrPopAssistant.Models;

namespace PrPopAssistant.Services;

public sealed class EdgePipeClient : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public async Task<BridgeHealth> CheckHealthAsync(AppSettings settings, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await TryLocalHealthAsync(settings.EdgePipePort, ct).ConfigureAwait(false) is { } local)
            {
                return local;
            }

            string script =
                $"$wc = New-Object System.Net.WebClient; $wc.Proxy = $null; $wc.Encoding = [System.Text.Encoding]::UTF8; "
                + $"$wc.DownloadString('http://127.0.0.1:{settings.EdgePipePort}/health')";
            string raw = await RunOnTunnelAsync(settings, script, 20, ct).ConfigureAwait(false);
            return ParseBridgeHealth(raw, $"PS Tunnel ({settings.AgentId})");
        }
        catch (Exception ex)
        {
            return new BridgeHealth
            {
                Reachable = false,
                ExtensionConnected = false,
                Transport = $"PS Tunnel ({settings.AgentId})",
                Error = ex.Message
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<BridgeHealth> StartBridgeAsync(AppSettings settings, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string dirExpr = string.IsNullOrWhiteSpace(settings.EdgePipeDir)
                ? "Join-Path ([Environment]::GetFolderPath('Desktop')) 'EdgePipe'"
                : $"'{EscapeSingleQuotes(settings.EdgePipeDir)}'";

            string script =
                $"$baseDir = {dirExpr}; "
                + "$ps1 = Join-Path $baseDir 'Start-EdgePipeBridge.ps1'; "
                + "$arg = '-NoExit -ExecutionPolicy RemoteSigned -File \"' + $ps1 + '\"'; "
                + "Start-Process -FilePath 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe' -ArgumentList $arg -WindowStyle Minimized | Out-Null; "
                + "$dl = (Get-Date).AddSeconds(12); "
                + "while ((Get-Date) -lt $dl) { try { $wc = New-Object System.Net.WebClient; $wc.Proxy = $null; "
                + $"Write-Output ($wc.DownloadString('http://127.0.0.1:{settings.EdgePipePort}/health')); return }} catch {{ Start-Sleep -Milliseconds 400 }} }}; "
                + "throw 'Bridge start timed out'";

            string raw = await RunOnTunnelAsync(settings, script, 25, ct).ConfigureAwait(false);
            return ParseBridgeHealth(raw, $"PS Tunnel ({settings.AgentId})");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PopOutcome> PopTorusAsync(AppSettings settings, string prUrl, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await TryLocalPopAsync(settings, prUrl, ct).ConfigureAwait(false) is { } localOutcome)
            {
                return localOutcome;
            }

            string dirExpr = string.IsNullOrWhiteSpace(settings.EdgePipeDir)
                ? "Join-Path ([Environment]::GetFolderPath('Desktop')) 'EdgePipe'"
                : $"'{EscapeSingleQuotes(settings.EdgePipeDir)}'";
            string safeUrl = EscapeSingleQuotes(prUrl);
            string safeEmail = EscapeSingleQuotes(settings.AccountEmail);

            string script =
                $"$baseDir = {dirExpr}; "
                + "$token = (Get-Content -Raw (Join-Path $baseDir 'token.txt')).Trim(); "
                + "$wc = New-Object System.Net.WebClient; $wc.Proxy = $null; $wc.Encoding = [System.Text.Encoding]::UTF8; "
                + "$wc.Headers.Add('X-EdgePipe-Token', $token); $wc.Headers.Add('Content-Type', 'application/json; charset=utf-8'); "
                + $"$body = @{{ action = 'pop_torus'; params = @{{ url = '{safeUrl}'; accountEmail = '{safeEmail}'; waitMs = 15000 }}; timeoutMs = 50000 }} | ConvertTo-Json -Depth 6 -Compress; "
                + $"$wc.UploadString('http://127.0.0.1:{settings.EdgePipePort}/cmd', 'POST', $body)";

            string raw = await RunOnTunnelAsync(settings, script, 65, ct).ConfigureAwait(false);
            return ParsePopOutcome(raw);
        }
        catch (Exception ex)
        {
            return new PopOutcome { Succeeded = false, Message = ex.Message };
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BridgeHealth?> TryLocalHealthAsync(int port, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            string raw = await http.GetStringAsync($"http://127.0.0.1:{port}/health", cts.Token).ConfigureAwait(false);
            return ParseBridgeHealth(raw, $"Localhost (127.0.0.1:{port})");
        }
        catch
        {
            return null;
        }
    }

    private async Task<PopOutcome?> TryLocalPopAsync(AppSettings settings, string prUrl, CancellationToken ct)
    {
        string dir = string.IsNullOrWhiteSpace(settings.EdgePipeDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "EdgePipe")
            : settings.EdgePipeDir;
        string tokenFile = Path.Combine(dir, "token.txt");
        if (!File.Exists(tokenFile))
        {
            return null;
        }
        if (await TryLocalHealthAsync(settings.EdgePipePort, ct).ConfigureAwait(false) is null)
        {
            return null;
        }

        string token = File.ReadAllText(tokenFile, Encoding.UTF8).Trim();
        string payload = JsonSerializer.Serialize(new
        {
            action = "pop_torus",
            @params = new { url = prUrl, accountEmail = settings.AccountEmail, waitMs = 15000 },
            timeoutMs = 50000
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{settings.EdgePipePort}/cmd");
        req.Headers.Add("X-EdgePipe-Token", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParsePopOutcome(body);
    }

    private async Task<string> RunOnTunnelAsync(
        AppSettings settings,
        string script,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (!File.Exists(settings.PsTunnelConfigPath))
        {
            throw new FileNotFoundException($"找不到 PS Tunnel 配置文件：{settings.PsTunnelConfigPath}");
        }

        using JsonDocument cfgDoc = JsonDocument.Parse(File.ReadAllText(settings.PsTunnelConfigPath));
        JsonElement root = cfgDoc.RootElement;
        string host = "127.0.0.1";
        int port = 8766;
        if (root.TryGetProperty("controlListen", out JsonElement listen))
        {
            if (listen.TryGetProperty("host", out JsonElement h) && h.ValueKind == JsonValueKind.String)
            {
                host = h.GetString() ?? host;
            }
            if (listen.TryGetProperty("port", out JsonElement p) && p.TryGetInt32(out int parsed))
            {
                port = parsed;
            }
        }
        string token = root.GetProperty("controlToken").GetString() ?? string.Empty;
        string baseUri = $"http://{host}:{port}";

        string payload = JsonSerializer.Serialize(new
        {
            agentId = settings.AgentId,
            action = "powershell",
            args = new { script },
            timeoutSeconds
        });

        using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUri}/v1/tasks");
        postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        postReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using HttpResponseMessage postResp = await http.SendAsync(postReq, ct).ConfigureAwait(false);
        string postBody = await postResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!postResp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"PS Tunnel 提交失败 ({(int)postResp.StatusCode}): {postBody}");
        }

        string taskId;
        using (JsonDocument createDoc = JsonDocument.Parse(postBody))
        {
            taskId = createDoc.RootElement.GetProperty("id").GetString()
                ?? throw new InvalidOperationException("Broker 未返回任务 ID。");
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds + 15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(300, ct).ConfigureAwait(false);
            using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUri}/v1/tasks/{taskId}");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage getResp = await http.SendAsync(getReq, ct).ConfigureAwait(false);
            string getBody = await getResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument taskDoc = JsonDocument.Parse(getBody);
            JsonElement tRoot = taskDoc.RootElement;
            string status = tRoot.TryGetProperty("status", out JsonElement st) ? (st.GetString() ?? string.Empty) : string.Empty;
            if (status is not ("succeeded" or "failed"))
            {
                continue;
            }

            JsonElement res = tRoot.GetProperty("result");
            bool ok = res.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                string err = res.TryGetProperty("error", out JsonElement errEl) ? errEl.ToString() : "Task failed";
                throw new InvalidOperationException(err);
            }

            if (!res.TryGetProperty("output", out JsonElement outEl))
            {
                return string.Empty;
            }
            if (outEl.ValueKind == JsonValueKind.String)
            {
                return outEl.GetString() ?? string.Empty;
            }
            if (outEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (JsonElement item in outEl.EnumerateArray())
                {
                    sb.AppendLine(item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString());
                }
                return sb.ToString();
            }
            return outEl.ToString();
        }

        throw new TimeoutException($"PS Tunnel 任务 {taskId} 超时。");
    }

    private static BridgeHealth ParseBridgeHealth(string raw, string transport)
    {
        int start = raw.IndexOf('{');
        if (start < 0)
        {
            throw new InvalidOperationException($"无效健康检查返回：{raw}");
        }
        using JsonDocument doc = JsonDocument.Parse(raw[start..]);
        JsonElement root = doc.RootElement;

        DateTimeOffset? hb = null;
        if (root.TryGetProperty("lastHeartbeatUtc", out JsonElement hbEl) && hbEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(hbEl.GetString(), out DateTimeOffset parsed))
        {
            hb = parsed;
        }

        return new BridgeHealth
        {
            Reachable = root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True,
            ExtensionConnected = root.TryGetProperty("extensionConnected", out JsonElement extEl)
                && extEl.ValueKind == JsonValueKind.True,
            ExtensionId = root.TryGetProperty("extensionId", out JsonElement idEl)
                ? (idEl.GetString() ?? string.Empty)
                : string.Empty,
            LastHeartbeatUtc = hb,
            Transport = transport
        };
    }

    private static PopOutcome ParsePopOutcome(string raw)
    {
        int start = raw.IndexOf('{');
        if (start < 0)
        {
            return new PopOutcome { Succeeded = false, Message = raw };
        }
        using JsonDocument doc = JsonDocument.Parse(raw[start..]);
        JsonElement root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            string err = root.TryGetProperty("error", out JsonElement errEl) ? errEl.ToString() : raw;
            return new PopOutcome { Succeeded = false, Message = err };
        }

        if (root.TryGetProperty("result", out JsonElement resEl) && resEl.ValueKind == JsonValueKind.Object)
        {
            bool popOk = resEl.TryGetProperty("popRes", out JsonElement prEl)
                && prEl.TryGetProperty("ok", out JsonElement prOk)
                && prOk.ValueKind == JsonValueKind.True;
            if (!popOk)
            {
                string reason = prEl.ValueKind == JsonValueKind.Object && prEl.TryGetProperty("reason", out JsonElement rEl)
                    ? (rEl.GetString() ?? "未找到 Proof of presence 按钮")
                    : "未能展开 Torus 菜单";
                return new PopOutcome { Succeeded = false, Message = reason };
            }

            bool clickedAcc = resEl.TryGetProperty("accountClick", out JsonElement acEl)
                && acEl.ValueKind == JsonValueKind.Object
                && acEl.TryGetProperty("clicked", out JsonElement cEl)
                && cEl.ValueKind == JsonValueKind.True;
            return new PopOutcome
            {
                Succeeded = true,
                Message = clickedAcc ? "已弹出 Torus 并点选账号，请在 SAW 输入 PIN" : "已弹出 Torus 登录窗口，请在 SAW 完成验证"
            };
        }

        return new PopOutcome { Succeeded = true, Message = "已触发 PoP" };
    }

    private static string EscapeSingleQuotes(string? input) => (input ?? string.Empty).Replace("'", "''");

    public void Dispose()
    {
        http.Dispose();
        gate.Dispose();
    }
}
