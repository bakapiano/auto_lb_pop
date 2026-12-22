using System.Text.Json;
using LockboxApprover.Models;

namespace LockboxApprover.Services;

public static class DmsParser
{
    public static PipeHealth ParseHealth(string rawOutput, bool tunnelReachable, bool agentConnected)
    {
        string json = DmsScripts.ExtractMarkedJson(rawOutput);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        bool pipeRunning = GetBool(root, "pipeRunning");
        if (!pipeRunning)
        {
            return new PipeHealth
            {
                TunnelReachable = tunnelReachable,
                AgentConnected = agentConnected,
                PipeRunning = false,
                Error = "PROD DMS Pipe Server 未运行"
            };
        }

        DateTimeOffset? expiresUtc = null;
        string? expStr = GetString(root, "ticketExpiresUtc");
        if (!string.IsNullOrWhiteSpace(expStr) && DateTimeOffset.TryParse(expStr, out DateTimeOffset parsed))
        {
            expiresUtc = parsed;
        }

        return new PipeHealth
        {
            TunnelReachable = tunnelReachable,
            AgentConnected = agentConnected,
            PipeRunning = true,
            PipePid = GetInt(root, "pid"),
            Mode = GetString(root, "mode") ?? string.Empty,
            ClientVersion = GetString(root, "clientVersion") ?? string.Empty,
            UserAlias = GetString(root, "userAlias") ?? string.Empty,
            TicketAuthenticated = GetBool(root, "ticketAuthenticated"),
            TicketExpiresUtc = expiresUtc,
            TicketRemainingMinutes = GetDouble(root, "ticketRemainingMin")
        };
    }

    public static IReadOnlyList<LockboxItem> ParsePendingItems(string rawPipeWrapper)
    {
        string innerOutput = UnwrapPipeEnvelope(rawPipeWrapper);
        string json = DmsScripts.ExtractMarkedJson(innerOutput);
        using JsonDocument doc = JsonDocument.Parse(json);

        var list = new List<LockboxItem>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                list.Add(ParseItem(el));
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            list.Add(ParseItem(doc.RootElement));
        }

        return list.OrderByDescending(i => i.RequestTimeUtc ?? DateTimeOffset.MinValue).ToList();
    }

    public static ApproveResult ParsePipeAction(string requestId, string rawOutput)
    {
        string wrappedJson = DmsScripts.ExtractMarkedJson(rawOutput);
        using JsonDocument doc = JsonDocument.Parse(wrappedJson);
        JsonElement root = doc.RootElement;

        bool ok = GetBool(root, "ok");
        string? err = GetString(root, "error");
        string? outText = GetString(root, "output");

        if (!ok || !string.IsNullOrWhiteSpace(err))
        {
            return new ApproveResult
            {
                RequestId = requestId,
                Succeeded = false,
                Message = !string.IsNullOrWhiteSpace(err) ? err : DmsScripts.Truncate(outText, 300)
            };
        }

        string msg = string.IsNullOrWhiteSpace(outText) ? "OK" : DmsScripts.Truncate(outText.Trim(), 300);
        if (msg.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return new ApproveResult { RequestId = requestId, Succeeded = false, Message = msg };
        }

        return new ApproveResult { RequestId = requestId, Succeeded = true, Message = msg };
    }

    private static string UnwrapPipeEnvelope(string rawPipeWrapper)
    {
        string trimmed = rawPipeWrapper.Trim();
        int jsonStart = trimmed.IndexOf('{');
        if (jsonStart < 0)
        {
            throw new InvalidOperationException($"Unexpected pipe output: {DmsScripts.Truncate(trimmed, 300)}");
        }
        using JsonDocument doc = JsonDocument.Parse(trimmed[jsonStart..]);
        JsonElement root = doc.RootElement;
        bool ok = GetBool(root, "ok");
        string? err = GetString(root, "error");
        if (!ok || !string.IsNullOrWhiteSpace(err))
        {
            throw new InvalidOperationException($"PROD DMS pipe error: {err ?? DmsScripts.Truncate(trimmed, 300)}");
        }
        return GetString(root, "output") ?? string.Empty;
    }

    private static LockboxItem ParseItem(JsonElement el)
    {
        DateTimeOffset? reqUtc = null;
        string? reqStr = GetString(el, "requestTimeUtc");
        if (!string.IsNullOrWhiteSpace(reqStr) && DateTimeOffset.TryParse(reqStr, out DateTimeOffset dt))
        {
            reqUtc = dt;
        }

        return new LockboxItem
        {
            RequestId = GetString(el, "requestId") ?? string.Empty,
            Requestor = GetString(el, "requestor") ?? string.Empty,
            Role = GetString(el, "role") ?? string.Empty,
            ApprovalStatus = GetString(el, "approvalStatus") ?? string.Empty,
            Status = GetString(el, "status") ?? string.Empty,
            Duration = GetString(el, "duration") ?? string.Empty,
            Reason = GetString(el, "reason") ?? string.Empty,
            Partition = GetString(el, "partition") ?? string.Empty,
            Team = GetString(el, "team") ?? string.Empty,
            Target = GetString(el, "target") ?? string.Empty,
            Subscription = GetString(el, "subscription") ?? string.Empty,
            PrivilegeLevel = GetString(el, "privilegeLevel") ?? string.Empty,
            RequestTimeUtc = reqUtc
        };
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement val))
        {
            return null;
        }
        if (val.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }
        return val.ToString();
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement val))
        {
            return false;
        }
        return val.ValueKind == JsonValueKind.True;
    }

    private static int? GetInt(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.Number
            && val.TryGetInt32(out int num))
        {
            return num;
        }
        return null;
    }

    private static double? GetDouble(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.Number
            && val.TryGetDouble(out double num))
        {
            return num;
        }
        return null;
    }
}
