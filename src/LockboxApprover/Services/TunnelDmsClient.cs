using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LockboxApprover.Models;

namespace LockboxApprover.Services;

public sealed class TunnelDmsClient : IDmsClient, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string configPath;
    private readonly string agentId;

    public TunnelDmsClient(string configPath, string agentId)
    {
        this.configPath = configPath;
        this.agentId = agentId;
    }

    public string TransportName => $"PS Tunnel ({agentId})";

    public async Task<PipeHealth> CheckHealthAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (bool tunnelOk, bool agentConnected, string? statusError) = await CheckAgentStatusAsync(ct)
                .ConfigureAwait(false);
            if (!tunnelOk || !agentConnected)
            {
                return new PipeHealth
                {
                    TunnelReachable = tunnelOk,
                    AgentConnected = agentConnected,
                    PipeRunning = false,
                    Error = statusError ?? "PS Tunnel Agent 未连接"
                };
            }

            string output = await ExecutePowerShellCoreAsync(DmsScripts.BuildHealthCheckScript(), 30, ct)
                .ConfigureAwait(false);
            return DmsParser.ParseHealth(output, true, true);
        }
        catch (Exception ex)
        {
            return new PipeHealth { TunnelReachable = false, AgentConnected = false, Error = ex.Message };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PipeHealth> LaunchPipeAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string output = await ExecutePowerShellCoreAsync(DmsScripts.BuildLaunchPipeScript(), 60, ct)
                .ConfigureAwait(false);
            return DmsParser.ParseHealth(output, true, true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ApproveResult> TriggerPinPromptAsync(QueryOptions options, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildTriggerPinScript(options);
            string output = await ExecutePowerShellCoreAsync(script, 120, ct).ConfigureAwait(false);
            return DmsParser.ParsePipeAction("PIN", output);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<LockboxItem>> ListPendingAsync(QueryOptions options, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildListPendingScript(options);
            string output = await ExecutePowerShellCoreAsync(script, 90, ct).ConfigureAwait(false);
            return DmsParser.ParsePendingItems(output);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ApproveResult> ApproveAsync(
        string requestId,
        string environment,
        string comment,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildApproveScript(requestId, environment, comment);
            string output = await ExecutePowerShellCoreAsync(script, 90, ct).ConfigureAwait(false);
            return DmsParser.ParsePipeAction(requestId, output);
        }
        finally
        {
            gate.Release();
        }
    }

    private (string BaseUri, string Token) ReadControlConfig()
    {
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException($"找不到 PS Tunnel 配置文件：{configPath}");
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement root = doc.RootElement;
        string host = "127.0.0.1";
        int port = 8766;
        if (root.TryGetProperty("controlListen", out JsonElement listen))
        {
            if (listen.TryGetProperty("host", out JsonElement h) && h.ValueKind == JsonValueKind.String)
            {
                host = h.GetString() ?? host;
            }
            if (listen.TryGetProperty("port", out JsonElement p) && p.TryGetInt32(out int parsedPort))
            {
                port = parsedPort;
            }
        }

        string token = root.GetProperty("controlToken").GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("PS Tunnel config.json 中缺少 controlToken。");
        }

        return ($"http://{host}:{port}", token);
    }

    private async Task<(bool TunnelOk, bool AgentConnected, string? Error)> CheckAgentStatusAsync(CancellationToken ct)
    {
        try
        {
            (string baseUri, string token) = ReadControlConfig();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUri}/v1/status");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, false, $"Broker 返回 {(int)resp.StatusCode}: {DmsScripts.Truncate(body, 160)}");
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("agents", out JsonElement agents)
                && agents.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement agent in agents.EnumerateArray())
                {
                    string? id = agent.TryGetProperty("agentId", out JsonElement idEl) ? idEl.GetString() : null;
                    if (string.Equals(id, agentId, StringComparison.OrdinalIgnoreCase))
                    {
                        bool connected = agent.TryGetProperty("connected", out JsonElement cEl)
                            && cEl.ValueKind == JsonValueKind.True;
                        string? err = connected ? null : $"Agent '{agentId}' 当前未连接";
                        return (true, connected, err);
                    }
                }
            }

            return (true, false, $"PS Tunnel 中未找到 Agent '{agentId}'");
        }
        catch (Exception ex)
        {
            return (false, false, $"无法连接本地 PS Tunnel Broker: {ex.Message}");
        }
    }

    private async Task<string> ExecutePowerShellCoreAsync(string script, int timeoutSeconds, CancellationToken ct)
    {
        (string baseUri, string token) = ReadControlConfig();
        string payload = JsonSerializer.Serialize(new
        {
            agentId,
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
            throw new InvalidOperationException($"提交任务失败 ({(int)postResp.StatusCode}): {postBody}");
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
            if (!getResp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"查询任务失败 ({(int)getResp.StatusCode}): {getBody}");
            }

            using JsonDocument taskDoc = JsonDocument.Parse(getBody);
            JsonElement root = taskDoc.RootElement;
            string status = root.TryGetProperty("status", out JsonElement stEl)
                ? (stEl.GetString() ?? string.Empty)
                : string.Empty;

            if (status is not ("succeeded" or "failed"))
            {
                continue;
            }

            if (!root.TryGetProperty("result", out JsonElement resultEl) || resultEl.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"任务 {taskId} 结束但无结果（status={status}）。");
            }

            bool ok = resultEl.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                string errText = resultEl.TryGetProperty("error", out JsonElement errEl)
                    ? errEl.ToString()
                    : $"Task {taskId} failed.";
                throw new InvalidOperationException(errText);
            }

            return ExtractResultOutput(resultEl);
        }

        throw new TimeoutException($"任务 {taskId} 等待超时（{timeoutSeconds + 15}s）。");
    }

    private static string ExtractResultOutput(JsonElement resultEl)
    {
        if (!resultEl.TryGetProperty("output", out JsonElement outEl))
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

    public void Dispose()
    {
        http.Dispose();
        gate.Dispose();
    }
}
