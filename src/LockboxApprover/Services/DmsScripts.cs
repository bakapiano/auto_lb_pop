using System.Text.RegularExpressions;
using LockboxApprover.Models;

namespace LockboxApprover.Services;

public static partial class DmsScripts
{
    public const string JsonStartMarker = "__LBJSON_START__";
    public const string JsonEndMarker = "__LBJSON_END__";

    [GeneratedRegex("^[A-Za-z0-9-]+$")]
    private static partial Regex RequestIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]+$")]
    private static partial Regex SafeTokenPattern();

    public static void ValidateRequestId(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern().IsMatch(requestId))
        {
            throw new ArgumentException($"Invalid RequestId format: '{requestId}'.", nameof(requestId));
        }
    }

    public static void ValidateToken(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || !SafeTokenPattern().IsMatch(value))
        {
            throw new ArgumentException($"Invalid {paramName}: '{value}'.", paramName);
        }
    }

    public static string SanitizeComment(string comment)
    {
        string cleaned = Regex.Replace(comment ?? "Approved", @"[\x00-\x1F\x7F]", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = "Approved";
        }
        if (cleaned.Length > 200)
        {
            cleaned = cleaned[..200];
        }
        return cleaned.Replace("'", "''");
    }

    public static string BuildHealthCheckScript() =>
        $$"""
        $ErrorActionPreference = 'Stop'
        $pipeExists = [System.IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\TorusProdDmsPipe'
        if (-not $pipeExists) {
            $res = [ordered]@{ pipeRunning = $false }
            Write-Output ('{{JsonStartMarker}}' + ($res | ConvertTo-Json -Compress) + '{{JsonEndMarker}}')
            return
        }
        $pingRaw = & "$env:USERPROFILE\TorusPipe\Invoke-ProdDmsPipe.ps1" -Command '__ping__' -RawJson
        $pingObj = $pingRaw | ConvertFrom-Json
        $ticketCmd = @'
        $c = $null
        try { $c = Get-DAuthMfaClient -dauthAuthorityEnvironment $global:DAuthAuthorityEnvironment } catch {}
        $t = [ordered]@{ authenticated = $false; expiresUtc = $null; remainingMin = $null }
        if ($c -and $c.AuthenticationTicket) {
            $e = $c.AuthenticationTicket.EndTimeUtc
            $t.authenticated = $true
            $t.expiresUtc = $e.ToUniversalTime().ToString('o')
            $t.remainingMin = [math]::Round(($e - [DateTime]::UtcNow).TotalMinutes, 1)
        }
        $t | ConvertTo-Json -Compress
        '@
        $ticketWrap = (& "$env:USERPROFILE\TorusPipe\Invoke-ProdDmsPipe.ps1" -Command $ticketCmd -RawJson) | ConvertFrom-Json
        $ticketObj = $null
        if ($ticketWrap.ok -and $ticketWrap.output) {
            try { $ticketObj = $ticketWrap.output.Trim() | ConvertFrom-Json } catch {}
        }
        $res = [ordered]@{
            pipeRunning = $true
            pid = $pingObj.pid
            mode = $pingObj.mode
            clientVersion = $pingObj.clientVersion
            userAlias = $pingObj.userAlias
            ticketAuthenticated = if ($ticketObj) { [bool]$ticketObj.authenticated } else { $false }
            ticketExpiresUtc = if ($ticketObj) { $ticketObj.expiresUtc } else { $null }
            ticketRemainingMin = if ($ticketObj) { $ticketObj.remainingMin } else { $null }
        }
        Write-Output ('{{JsonStartMarker}}' + ($res | ConvertTo-Json -Compress) + '{{JsonEndMarker}}')
        """;

    public static string BuildLaunchPipeScript() =>
        $$"""
        $ErrorActionPreference = 'Stop'
        $pipeExists = [System.IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\TorusProdDmsPipe'
        if (-not $pipeExists) {
            $serverPath = "$env:USERPROFILE\TorusPipe\Start-ProdDmsPipeServer.ps1"
            $proc = Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -ArgumentList @('-NoExit', '-ExecutionPolicy', 'RemoteSigned', '-File', $serverPath) -WindowStyle Normal -PassThru
            $deadline = (Get-Date).AddSeconds(45)
            while ((Get-Date) -lt $deadline) {
                if ([System.IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\TorusProdDmsPipe') { break }
                Start-Sleep -Milliseconds 500
            }
        }
        {{BuildHealthCheckScript()}}
        """;

    public static string BuildTriggerPinScript(QueryOptions options)
    {
        ValidateToken(options.Approver, nameof(options.Approver));
        ValidateToken(options.Environment, nameof(options.Environment));
        return $$"""
        $ErrorActionPreference = 'Stop'
        $inner = "Get-LockBoxRequest -Approver '{{options.Approver}}' -ApprovalStatus Pending -Environment '{{options.Environment}}' -createTimeAfter (Get-Date).AddMinutes(-1) | Select-Object -First 1 | Out-Null; 'PIN_OK'"
        $raw = & "$env:USERPROFILE\TorusPipe\Invoke-ProdDmsPipe.ps1" -Command $inner -RawJson
        Write-Output ('{{JsonStartMarker}}' + $raw + '{{JsonEndMarker}}')
        """;
    }

    public static string BuildListPendingScript(QueryOptions options)
    {
        ValidateToken(options.Approver, nameof(options.Approver));
        ValidateToken(options.Environment, nameof(options.Environment));
        int hours = Math.Clamp(options.LookbackHours, 1, 336);
        return $$"""
        $ErrorActionPreference = 'Stop'
        $inner = @'
        $items = @(Get-LockBoxRequest -Approver '{{options.Approver}}' -ApprovalStatus Pending -Environment '{{options.Environment}}' -createTimeAfter (Get-Date).AddHours(-{{hours}}) | Select-Object -First 200)
        $out = @()
        foreach ($x in $items) {
            if ($null -eq $x -or [string]::IsNullOrWhiteSpace($x.RequestId)) { continue }
            $subName = ''
            $privLevel = ''
            if ($x.Json) {
                try {
                    $j = $x.Json | ConvertFrom-Json
                    if ($j.ActionParameters) {
                        if ($j.ActionParameters.SubscriptionNames) { $subName = [string]$j.ActionParameters.SubscriptionNames }
                        if ($j.ActionParameters.PrivilegeLevel) { $privLevel = [string]$j.ActionParameters.PrivilegeLevel }
                    }
                } catch {}
            }
            $reqUtc = $null
            if ($x.RequestTime -is [DateTime]) {
                $reqUtc = $x.RequestTime.ToUniversalTime().ToString('o')
            } elseif ($x.RequestTime) {
                try { $reqUtc = ([DateTime]$x.RequestTime).ToUniversalTime().ToString('o') } catch {}
            }
            $out += [ordered]@{
                requestId = [string]$x.RequestId
                requestor = [string]$x.Requestor
                role = [string]$x.Role
                approvalStatus = [string]$x.ApprovalStatus
                status = [string]$x.Status
                duration = [string]$x.Duration
                reason = [string]$x.Reason
                partition = [string]$x.Partition
                team = [string]$x.Team
                target = [string]$x.Target
                subscription = $subName
                privilegeLevel = $privLevel
                requestTimeUtc = $reqUtc
            }
        }
        '{{JsonStartMarker}}' + (ConvertTo-Json -InputObject @($out) -Depth 5 -Compress) + '{{JsonEndMarker}}'
        '@
        $raw = & "$env:USERPROFILE\TorusPipe\Invoke-ProdDmsPipe.ps1" -Command $inner -RawJson
        Write-Output $raw
        """;
    }

    public static string BuildApproveScript(string requestId, string environment, string comment)
    {
        ValidateRequestId(requestId);
        ValidateToken(environment, nameof(environment));
        string safeComment = SanitizeComment(comment);
        return $$"""
        $ErrorActionPreference = 'Stop'
        $inner = "Set-LockBoxRequest -RequestId '{{requestId}}' -Decision Approve -Comment '{{safeComment}}' -Environment '{{environment}}'"
        $raw = & "$env:USERPROFILE\TorusPipe\Invoke-ProdDmsPipe.ps1" -Command $inner -RawJson
        Write-Output ('{{JsonStartMarker}}' + $raw + '{{JsonEndMarker}}')
        """;
    }

    public static string ExtractMarkedJson(string text)
    {
        int start = text.IndexOf(JsonStartMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException($"Expected JSON marker not found in output: {Truncate(text, 300)}");
        }
        start += JsonStartMarker.Length;
        int end = text.IndexOf(JsonEndMarker, start, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"End JSON marker not found in output: {Truncate(text, 300)}");
        }
        return text[start..end].Trim();
    }

    public static string Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        if (text.Length <= maxLen)
        {
            return text;
        }
        return text[..maxLen] + "...";
    }
}
