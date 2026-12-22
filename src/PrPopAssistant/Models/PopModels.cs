using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PrPopAssistant.Models;

public sealed class BridgeHealth
{
    public bool Reachable { get; init; }
    public bool ExtensionConnected { get; init; }
    public string ExtensionId { get; init; } = string.Empty;
    public DateTimeOffset? LastHeartbeatUtc { get; init; }
    public string Transport { get; init; } = string.Empty;
    public string? Error { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class PopRequest : INotifyPropertyChanged
{
    private string state = "待处理";

    public string RequestKey { get; init; } = string.Empty;
    public string PrUrl { get; init; } = string.Empty;
    public string Repo { get; init; } = string.Empty;
    public string PrId { get; init; } = string.Empty;
    public string SenderName { get; init; } = string.Empty;
    public string SenderId { get; init; } = string.Empty;
    public string ChatId { get; init; } = string.Empty;
    public DateTimeOffset ReceivedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string ReceivedLocal => ReceivedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss");

    public string State
    {
        get => state;
        set
        {
            if (state != value)
            {
                state = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PopOutcome
{
    public bool Succeeded { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class AppSettings
{
    public string QueueUrl { get; set; } = string.Empty;
    public string AccountEmail { get; set; } = string.Empty;
    public string PsTunnelConfigPath { get; set; } = @"D:\ps_tunnel\server\config.json";
    public string AgentId { get; set; } = "agent-a";
    public string EdgePipeDir { get; set; } = string.Empty;
    public int EdgePipePort { get; set; } = 18765;
    public int PollIntervalSeconds { get; set; } = 10;
    public bool AutoPopEnabled { get; set; } = true;
}
