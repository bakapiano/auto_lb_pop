using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LockboxApprover.Models;

public sealed class PipeHealth
{
    public bool TunnelReachable { get; init; }
    public bool AgentConnected { get; init; }
    public bool PipeRunning { get; init; }
    public int? PipePid { get; init; }
    public string Mode { get; init; } = string.Empty;
    public string ClientVersion { get; init; } = string.Empty;
    public string UserAlias { get; init; } = string.Empty;
    public bool TicketAuthenticated { get; init; }
    public DateTimeOffset? TicketExpiresUtc { get; init; }
    public double? TicketRemainingMinutes { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool NeedsPin
    {
        get
        {
            if (!PipeRunning)
            {
                return true;
            }
            if (!TicketAuthenticated)
            {
                return true;
            }
            return TicketRemainingMinutes.HasValue && TicketRemainingMinutes.Value <= 0;
        }
    }
}

public sealed class LockboxItem : INotifyPropertyChanged
{
    private bool isSelected;
    private string actionState = string.Empty;

    public string RequestId { get; init; } = string.Empty;
    public string Requestor { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string ApprovalStatus { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Duration { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string Partition { get; init; } = string.Empty;
    public string Team { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Subscription { get; init; } = string.Empty;
    public string PrivilegeLevel { get; init; } = string.Empty;
    public DateTimeOffset? RequestTimeUtc { get; init; }
    public bool IsWhitelisted { get; set; }

    public string TargetDisplay
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Subscription))
            {
                return Subscription;
            }
            if (!string.IsNullOrWhiteSpace(Target))
            {
                return Target;
            }
            if (!string.IsNullOrWhiteSpace(Team))
            {
                return Team;
            }
            return Partition;
        }
    }

    public string RequestTimeLocal
    {
        get
        {
            if (!RequestTimeUtc.HasValue)
            {
                return "-";
            }
            return RequestTimeUtc.Value.ToLocalTime().ToString("MM-dd HH:mm:ss");
        }
    }

    public string WhitelistBadge => IsWhitelisted ? "白名单" : string.Empty;

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected != value)
            {
                isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public string ActionState
    {
        get => actionState;
        set
        {
            if (actionState != value)
            {
                actionState = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ApproveResult
{
    public string RequestId { get; init; } = string.Empty;
    public bool Succeeded { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class QueryOptions
{
    public string Approver { get; init; } = string.Empty;
    public string Environment { get; init; } = "TRS";
    public int LookbackHours { get; init; } = 72;
}

public sealed class AppSettings
{
    public string TransportMode { get; set; } = "Auto";
    public string PsTunnelConfigPath { get; set; } = @"D:\ps_tunnel\server\config.json";
    public string AgentId { get; set; } = "agent-a";
    public string ApproverAlias { get; set; } = string.Empty;
    public string Environment { get; set; } = "TRS";
    public int LookbackHours { get; set; } = 72;
    public int PollIntervalSeconds { get; set; } = 60;
    public string ApproveComment { get; set; } = "Approved";
    public string WhitelistAliases { get; set; } = string.Empty;

    public HashSet<string> GetWhitelistSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] parts = WhitelistAliases.Split([',', ';', ' ', '\r', '\n', '\t', '、', '，'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            set.Add(part);
        }
        return set;
    }
}

public sealed class AuditEntry
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Mode { get; init; } = string.Empty;
    public string RequestId { get; init; } = string.Empty;
    public string Requestor { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public bool Succeeded { get; init; }
    public string Message { get; init; } = string.Empty;
}
