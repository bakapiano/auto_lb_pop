using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PrPopAssistant.Models;

namespace PrPopAssistant.Services;

public sealed class QueueClient : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private string? cachedToken;
    private DateTimeOffset tokenExpiryUtc = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<PopRequest>> DequeueAsync(string queueUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(queueUrl))
        {
            return [];
        }

        string baseQueue = queueUrl.Trim().TrimEnd('/');
        string token = await GetStorageTokenAsync(ct).ConfigureAwait(false);
        string getUri = $"{baseQueue}/messages?numofmessages=16&visibilitytimeout=30";

        using var req = new HttpRequestMessage(HttpMethod.Get, getUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("x-ms-version", "2020-10-02");
        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode is 401 or 403)
            {
                cachedToken = null;
            }
            throw new InvalidOperationException($"读取队列失败 ({(int)resp.StatusCode}): {Truncate(xml, 260)}");
        }

        var results = new List<PopRequest>();
        XDocument doc = XDocument.Parse(xml);
        foreach (XElement msgEl in doc.Descendants("QueueMessage"))
        {
            string? msgId = msgEl.Element("MessageId")?.Value;
            string? popReceipt = msgEl.Element("PopReceipt")?.Value;
            string? rawText = msgEl.Element("MessageText")?.Value;
            if (string.IsNullOrWhiteSpace(msgId) || string.IsNullOrWhiteSpace(popReceipt))
            {
                continue;
            }

            PopRequest? parsed = ParsePayload(rawText);
            if (parsed is not null)
            {
                results.Add(parsed);
            }

            await DeleteMessageAsync(baseQueue, msgId, popReceipt, token, ct).ConfigureAwait(false);
        }

        return results;
    }

    private async Task DeleteMessageAsync(
        string baseQueue,
        string msgId,
        string popReceipt,
        string token,
        CancellationToken ct)
    {
        string delUri = $"{baseQueue}/messages/{Uri.EscapeDataString(msgId)}?popreceipt={Uri.EscapeDataString(popReceipt)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, delUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("x-ms-version", "2020-10-02");
        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        _ = resp.StatusCode;
    }

    private async Task<string> GetStorageTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(cachedToken) && DateTimeOffset.UtcNow < tokenExpiryUtc)
        {
            return cachedToken;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c az account get-access-token --resource https://storage.azure.com/ --query accessToken -o tsv",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 az CLI 获取 Storage Entra Token。");

        string stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        string token = stdout.Trim();
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"获取 Storage Token 失败（请先执行 az login）：{Truncate(stderr, 260)}");
        }

        cachedToken = token;
        tokenExpiryUtc = DateTimeOffset.UtcNow.AddMinutes(25);
        return token;
    }

    private static PopRequest? ParsePayload(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string json = rawText.Trim();
        if (!json.StartsWith('{'))
        {
            try
            {
                json = Encoding.UTF8.GetString(Convert.FromBase64String(json));
            }
            catch
            {
                return null;
            }
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string prUrl = GetStr(root, "prUrl");
            if (string.IsNullOrWhiteSpace(prUrl))
            {
                return null;
            }

            DateTimeOffset created = DateTimeOffset.UtcNow;
            string createdStr = GetStr(root, "createdUtc");
            if (!string.IsNullOrWhiteSpace(createdStr) && DateTimeOffset.TryParse(createdStr, out DateTimeOffset dt))
            {
                created = dt;
            }

            return new PopRequest
            {
                RequestKey = GetStr(root, "requestKey"),
                PrUrl = prUrl,
                Repo = GetStr(root, "repo"),
                PrId = GetStr(root, "prId"),
                SenderName = GetStr(root, "senderName"),
                SenderId = GetStr(root, "senderId"),
                ChatId = GetStr(root, "chatId"),
                ReceivedUtc = created
            };
        }
        catch
        {
            return null;
        }
    }

    private static string GetStr(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
        {
            return val.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }
        return s.Length <= max ? s : s[..max] + "...";
    }

    public void Dispose() => http.Dispose();
}
