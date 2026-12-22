using LockboxApprover.Models;

namespace LockboxApprover.Services;

public interface IDmsClient
{
    string TransportName { get; }
    Task<PipeHealth> CheckHealthAsync(CancellationToken ct);
    Task<PipeHealth> LaunchPipeAsync(CancellationToken ct);
    Task<ApproveResult> TriggerPinPromptAsync(QueryOptions options, CancellationToken ct);
    Task<IReadOnlyList<LockboxItem>> ListPendingAsync(QueryOptions options, CancellationToken ct);
    Task<ApproveResult> ApproveAsync(string requestId, string environment, string comment, CancellationToken ct);
}
