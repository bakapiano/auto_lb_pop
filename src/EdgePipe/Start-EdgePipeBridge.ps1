param(
    [int]$Port = 18765
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$tokenPath = Join-Path $baseDir 'token.txt'
if (-not (Test-Path $tokenPath)) {
    throw "Missing token file: $tokenPath. Run Setup-EdgePipe.ps1 first."
}
$expectedToken = (Get-Content -Raw -Encoding UTF8 $tokenPath).Trim()
$logPath = Join-Path $baseDir 'bridge.log'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$wsMagic = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11'

function Write-Log([string]$msg) {
    $line = "[{0}] {1}" -f ([DateTime]::UtcNow.ToString('HH:mm:ss.fff')), $msg
    try { [System.IO.File]::AppendAllText($logPath, $line + "`r`n", $utf8NoBom) } catch {}
}

function Send-HttpJson($stream, [int]$statusCode, [string]$json) {
    $reason = switch ($statusCode) {
        200 { 'OK' }
        400 { 'Bad Request' }
        401 { 'Unauthorized' }
        403 { 'Forbidden' }
        404 { 'Not Found' }
        503 { 'Service Unavailable' }
        504 { 'Gateway Timeout' }
        default { 'Error' }
    }
    $bodyBytes = $utf8NoBom.GetBytes($json)
    $headerText = "HTTP/1.1 $statusCode $reason`r`nContent-Type: application/json; charset=utf-8`r`nContent-Length: $($bodyBytes.Length)`r`nConnection: close`r`n`r`n"
    $headerBytes = [System.Text.Encoding]::ASCII.GetBytes($headerText)
    try {
        $stream.Write($headerBytes, 0, $headerBytes.Length)
        $stream.Write($bodyBytes, 0, $bodyBytes.Length)
        $stream.Flush()
    } catch {}
}

function Send-WsFrame($stream, [byte]$opcode, [byte[]]$payload) {
    $len = if ($null -eq $payload) { 0 } else { $payload.Length }
    $header = New-Object System.Collections.Generic.List[byte]
    $header.Add([byte](0x80 -bor ($opcode -band 0x0F)))
    if ($len -lt 126) {
        $header.Add([byte]$len)
    } elseif ($len -le 65535) {
        $header.Add([byte]126)
        $header.Add([byte](($len -shr 8) -band 0xFF))
        $header.Add([byte]($len -band 0xFF))
    } else {
        $header.Add([byte]127)
        for ($shift = 56; $shift -ge 0; $shift -= 8) {
            $header.Add([byte](([int64]$len -shr $shift) -band 0xFF))
        }
    }
    $hb = $header.ToArray()
    $stream.Write($hb, 0, $hb.Length)
    if ($len -gt 0) {
        $stream.Write($payload, 0, $len)
    }
    $stream.Flush()
}

function Send-WsText($stream, [string]$text) {
    Send-WsFrame $stream 0x1 ($utf8NoBom.GetBytes($text))
}

function Read-HttpRequest($stream) {
    $buf = New-Object byte[] 4096
    $ms = New-Object System.IO.MemoryStream
    $headerEnd = -1
    $deadline = [DateTime]::UtcNow.AddSeconds(3)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (-not $stream.DataAvailable) {
            Start-Sleep -Milliseconds 10
            continue
        }
        $n = $stream.Read($buf, 0, $buf.Length)
        if ($n -le 0) { break }
        $ms.Write($buf, 0, $n)
        $arr = $ms.ToArray()
        for ($i = 0; $i -le ($arr.Length - 4); $i++) {
            if ($arr[$i] -eq 13 -and $arr[$i+1] -eq 10 -and $arr[$i+2] -eq 13 -and $arr[$i+3] -eq 10) {
                $headerEnd = $i
                break
            }
        }
        if ($headerEnd -ge 0) { break }
        if ($arr.Length -gt 65536) { break }
    }
    if ($headerEnd -lt 0) { return $null }

    $allBytes = $ms.ToArray()
    $headerText = [System.Text.Encoding]::ASCII.GetString($allBytes, 0, $headerEnd)
    $lines = $headerText -split "`r`n"
    $reqParts = $lines[0].Split(' ')
    if ($reqParts.Length -lt 2) { return $null }

    $headers = @{}
    for ($i = 1; $i -lt $lines.Length; $i++) {
        $colon = $lines[$i].IndexOf(':')
        if ($colon -gt 0) {
            $k = $lines[$i].Substring(0, $colon).Trim().ToLowerInvariant()
            $v = $lines[$i].Substring($colon + 1).Trim()
            $headers[$k] = $v
        }
    }

    $contentLen = 0
    if ($headers.ContainsKey('content-length')) {
        [void][int]::TryParse($headers['content-length'], [ref]$contentLen)
    }

    $bodyStart = $headerEnd + 4
    $bodyStream = New-Object System.IO.MemoryStream
    if ($allBytes.Length -gt $bodyStart) {
        $bodyStream.Write($allBytes, $bodyStart, $allBytes.Length - $bodyStart)
    }
    while ($bodyStream.Length -lt $contentLen -and [DateTime]::UtcNow -lt $deadline) {
        if (-not $stream.DataAvailable) {
            Start-Sleep -Milliseconds 10
            continue
        }
        $need = [Math]::Min($buf.Length, $contentLen - [int]$bodyStream.Length)
        $n = $stream.Read($buf, 0, $need)
        if ($n -le 0) { break }
        $bodyStream.Write($buf, 0, $n)
    }

    $rawTarget = $reqParts[1]
    $qIdx = $rawTarget.IndexOf('?')
    $path = if ($qIdx -ge 0) { $rawTarget.Substring(0, $qIdx) } else { $rawTarget }
    $query = @{}
    if ($qIdx -ge 0) {
        foreach ($pair in $rawTarget.Substring($qIdx + 1).Split('&')) {
            if (-not $pair) { continue }
            $kv = $pair.Split('=', 2)
            $qk = [System.Uri]::UnescapeDataString($kv[0])
            $qv = if ($kv.Length -gt 1) { [System.Uri]::UnescapeDataString($kv[1]) } else { '' }
            $query[$qk] = $qv
        }
    }

    return @{
        Method  = $reqParts[0].ToUpperInvariant()
        Path    = $path
        Query   = $query
        Headers = $headers
        Body    = $utf8NoBom.GetString($bodyStream.ToArray())
    }
}

function Close-WsState([ref]$state, $pendingCmds, [string]$reason) {
    if ($null -ne $state.Value.Client) {
        try { $state.Value.Stream.Close() } catch {}
        try { $state.Value.Client.Close() } catch {}
        Write-Log "WS disconnected ($reason)"
    }
    $state.Value.Client = $null
    $state.Value.Stream = $null
    $state.Value.ReadTask = $null
    $state.Value.Accum.Clear()
    $state.Value.FragBytes.Clear()

    foreach ($id in @($pendingCmds.Keys)) {
        $w = $pendingCmds[$id]
        $pendingCmds.Remove($id)
        Send-HttpJson $w.Stream 503 '{"ok":false,"error":"Extension disconnected"}'
        try { $w.Client.Close() } catch {}
    }
}

$listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
$listener.Start()
Write-Log "EdgePipe bridge listening on http://127.0.0.1:$Port"
Write-Output "EdgePipe bridge listening on http://127.0.0.1:$Port"

$wsState = @{
    Client           = $null
    Stream           = $null
    ReadTask         = $null
    ReadBuf          = (New-Object byte[] 65536)
    Accum            = (New-Object System.Collections.Generic.List[byte])
    FragBytes        = (New-Object System.Collections.Generic.List[byte])
    ExtId            = ''
    LastHeartbeatUtc = $null
}
$pendingCmds = @{}
$acceptTask = $listener.AcceptTcpClientAsync()

try {
    while ($true) {
        $waitTasks = New-Object System.Collections.Generic.List[System.Threading.Tasks.Task]
        $waitTasks.Add($acceptTask)
        if ($null -ne $wsState.ReadTask) {
            $waitTasks.Add($wsState.ReadTask)
        }
        [void][System.Threading.Tasks.Task]::WaitAny($waitTasks.ToArray(), 50)

        # 1. Handle incoming HTTP / WebSocket upgrade connections
        if ($acceptTask.IsCompleted) {
            $tcp = $null
            try { $tcp = $acceptTask.GetAwaiter().GetResult() } catch {}
            $acceptTask = $listener.AcceptTcpClientAsync()

            if ($null -ne $tcp) {
                $keepOpen = $false
                try {
                    $stream = $tcp.GetStream()
                    $req = Read-HttpRequest $stream
                    if ($null -eq $req) {
                        $tcp.Close()
                    } elseif ($req.Method -eq 'GET' -and $req.Path -eq '/health') {
                        $hbStr = if ($wsState.LastHeartbeatUtc) { $wsState.LastHeartbeatUtc.ToString('o') } else { $null }
                        $healthJson = ([ordered]@{
                            ok                 = $true
                            port               = $Port
                            extensionConnected = ($null -ne $wsState.Client)
                            extensionId        = $wsState.ExtId
                            lastHeartbeatUtc   = $hbStr
                        } | ConvertTo-Json -Compress)
                        Send-HttpJson $stream 200 $healthJson
                    } elseif ($req.Method -eq 'GET' -and $req.Path -eq '/ws') {
                        $qToken = if ($req.Query.ContainsKey('token')) { $req.Query['token'] } else { '' }
                        $origin = if ($req.Headers.ContainsKey('origin')) { $req.Headers['origin'] } else { '' }
                        $wsKey  = if ($req.Headers.ContainsKey('sec-websocket-key')) { $req.Headers['sec-websocket-key'] } else { '' }
                        if ($qToken -ne $expectedToken) {
                            Send-HttpJson $stream 401 '{"ok":false,"error":"Invalid token"}'
                        } elseif (-not $origin.StartsWith('chrome-extension://') -and -not $origin.StartsWith('extension://')) {
                            Send-HttpJson $stream 403 '{"ok":false,"error":"Invalid origin"}'
                        } elseif ([string]::IsNullOrWhiteSpace($wsKey)) {
                            Send-HttpJson $stream 400 '{"ok":false,"error":"Missing Sec-WebSocket-Key"}'
                        } else {
                            $sha1 = [System.Security.Cryptography.SHA1]::Create()
                            $acceptKey = [Convert]::ToBase64String($sha1.ComputeHash([System.Text.Encoding]::ASCII.GetBytes($wsKey + $wsMagic)))
                            $sha1.Dispose()
                            $resp = "HTTP/1.1 101 Switching Protocols`r`nUpgrade: websocket`r`nConnection: Upgrade`r`nSec-WebSocket-Accept: $acceptKey`r`n`r`n"
                            $rb = [System.Text.Encoding]::ASCII.GetBytes($resp)
                            $stream.Write($rb, 0, $rb.Length)
                            $stream.Flush()

                            Close-WsState ([ref]$wsState) $pendingCmds 'replaced'
                            $wsState.Client = $tcp
                            $wsState.Stream = $stream
                            $wsState.ExtId = if ($req.Query.ContainsKey('extId')) { $req.Query['extId'] } else { '' }
                            $wsState.LastHeartbeatUtc = [DateTime]::UtcNow
                            $wsState.ReadTask = $stream.ReadAsync($wsState.ReadBuf, 0, $wsState.ReadBuf.Length)
                            $keepOpen = $true
                            Write-Log "WS connected: extId=$($wsState.ExtId)"
                        }
                    } elseif ($req.Method -eq 'POST' -and $req.Path -eq '/cmd') {
                        $hdrToken = if ($req.Headers.ContainsKey('x-edgepipe-token')) { $req.Headers['x-edgepipe-token'] } else { '' }
                        if ($hdrToken -ne $expectedToken) {
                            Send-HttpJson $stream 401 '{"ok":false,"error":"Invalid X-EdgePipe-Token"}'
                        } elseif ($null -eq $wsState.Stream) {
                            Send-HttpJson $stream 503 '{"ok":false,"error":"EdgePipe extension not connected"}'
                        } else {
                            $cmdObj = $null
                            try { $cmdObj = $req.Body | ConvertFrom-Json } catch {}
                            if ($null -eq $cmdObj -or [string]::IsNullOrWhiteSpace($cmdObj.action)) {
                                Send-HttpJson $stream 400 '{"ok":false,"error":"Missing action"}'
                            } else {
                                $cmdId = [Guid]::NewGuid().ToString('N')
                                $timeoutMs = 30000
                                if ($cmdObj.timeoutMs -and [int]$cmdObj.timeoutMs -gt 0) {
                                    $timeoutMs = [Math]::Min([int]$cmdObj.timeoutMs, 120000)
                                }
                                $paramsObj = if ($null -ne $cmdObj.params) { $cmdObj.params } else { @{} }
                                $wireJson = ([ordered]@{
                                    id     = $cmdId
                                    action = [string]$cmdObj.action
                                    params = $paramsObj
                                } | ConvertTo-Json -Depth 10 -Compress)
                                Write-Log "WS TX cmd: $wireJson"
                                Send-WsText $wsState.Stream $wireJson
                                $pendingCmds[$cmdId] = @{
                                    Client      = $tcp
                                    Stream      = $stream
                                    DeadlineUtc = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
                                }
                                $keepOpen = $true
                            }
                        }
                    } else {
                        Send-HttpJson $stream 404 '{"ok":false,"error":"Not found"}'
                    }
                } catch {
                    Write-Log "HTTP error: $($_.Exception.Message)"
                } finally {
                    if (-not $keepOpen) {
                        try { $tcp.Close() } catch {}
                    }
                }
            }
        }

        # 2. Handle incoming WebSocket frames from the Edge extension
        if ($null -ne $wsState.ReadTask -and $wsState.ReadTask.IsCompleted) {
            $bytesRead = 0
            $readErr = $null
            try { $bytesRead = $wsState.ReadTask.GetAwaiter().GetResult() } catch { $readErr = $_.Exception.Message }

            if ($null -ne $readErr -or $bytesRead -le 0) {
                Close-WsState ([ref]$wsState) $pendingCmds ($(if ($readErr) { $readErr } else { 'EOF' }))
            } else {
                for ($i = 0; $i -lt $bytesRead; $i++) {
                    $wsState.Accum.Add($wsState.ReadBuf[$i])
                }

                $wsClosed = $false
                while ($wsState.Accum.Count -ge 2) {
                    $b0 = $wsState.Accum[0]
                    $b1 = $wsState.Accum[1]
                    $fin = (($b0 -band 0x80) -ne 0)
                    $opcode = ($b0 -band 0x0F)
                    $masked = (($b1 -band 0x80) -ne 0)
                    [int64]$payLen = ($b1 -band 0x7F)
                    $offset = 2

                    if ($payLen -eq 126) {
                        if ($wsState.Accum.Count -lt 4) { break }
                        $payLen = ([int]$wsState.Accum[2] -shl 8) -bor [int]$wsState.Accum[3]
                        $offset = 4
                    } elseif ($payLen -eq 127) {
                        if ($wsState.Accum.Count -lt 10) { break }
                        $payLen = 0
                        for ($k = 0; $k -lt 8; $k++) {
                            $payLen = ($payLen -shl 8) -bor [int64]$wsState.Accum[2 + $k]
                        }
                        $offset = 10
                    }

                    $maskBytes = $null
                    if ($masked) {
                        if ($wsState.Accum.Count -lt ($offset + 4)) { break }
                        $maskBytes = [byte[]]@($wsState.Accum[$offset], $wsState.Accum[$offset+1], $wsState.Accum[$offset+2], $wsState.Accum[$offset+3])
                        $offset += 4
                    }

                    if ($wsState.Accum.Count -lt ($offset + $payLen)) { break }

                    $payload = New-Object byte[] $payLen
                    if ($masked) {
                        for ($j = 0; $j -lt $payLen; $j++) {
                            $payload[$j] = [byte]($wsState.Accum[$offset + $j] -bxor $maskBytes[$j % 4])
                        }
                    } elseif ($payLen -gt 0) {
                        $wsState.Accum.CopyTo($offset, $payload, 0, [int]$payLen)
                    }
                    $wsState.Accum.RemoveRange(0, $offset + [int]$payLen)

                    if ($opcode -eq 0x8) {
                        $wsClosed = $true
                        break
                    } elseif ($opcode -eq 0x9) {
                        try { Send-WsFrame $wsState.Stream 0xA $payload } catch { $wsClosed = $true; break }
                    } elseif ($opcode -eq 0x1 -or $opcode -eq 0x0) {
                        if ($payload.Length -gt 0) {
                            $wsState.FragBytes.AddRange($payload)
                        }
                        if ($fin) {
                            $msgText = $utf8NoBom.GetString($wsState.FragBytes.ToArray())
                            $wsState.FragBytes.Clear()
                            $wsState.LastHeartbeatUtc = [DateTime]::UtcNow

                            $msgObj = $null
                            try { $msgObj = $msgText | ConvertFrom-Json } catch {}
                            if ($null -ne $msgObj) {
                                if ($msgObj.type -eq 'ping') {
                                    try { Send-WsText $wsState.Stream '{"type":"pong"}' } catch { $wsClosed = $true; break }
                                } elseif ($msgObj.type -eq 'hello') {
                                    if ($msgObj.extId) { $wsState.ExtId = [string]$msgObj.extId }
                                } elseif ($msgObj.id) {
                                    $rid = [string]$msgObj.id
                                    $preview = if ($msgText.Length -gt 240) { $msgText.Substring(0, 240) + '...' } else { $msgText }
                                    Write-Log "WS RX resp: $preview"
                                    if ($pendingCmds.ContainsKey($rid)) {
                                        $w = $pendingCmds[$rid]
                                        $pendingCmds.Remove($rid)
                                        Send-HttpJson $w.Stream 200 $msgText
                                        try { $w.Client.Close() } catch {}
                                    }
                                }
                            }
                        }
                    }
                }

                if ($wsClosed) {
                    Close-WsState ([ref]$wsState) $pendingCmds 'client close'
                } elseif ($null -ne $wsState.Stream) {
                    $wsState.ReadTask = $wsState.Stream.ReadAsync($wsState.ReadBuf, 0, $wsState.ReadBuf.Length)
                }
            }
        }

        # 3. Expire timed-out HTTP /cmd waiters
        if ($pendingCmds.Count -gt 0) {
            $nowUtc = [DateTime]::UtcNow
            foreach ($id in @($pendingCmds.Keys)) {
                if ($nowUtc -ge $pendingCmds[$id].DeadlineUtc) {
                    $w = $pendingCmds[$id]
                    $pendingCmds.Remove($id)
                    Send-HttpJson $w.Stream 504 '{"ok":false,"error":"Extension command timed out"}'
                    try { $w.Client.Close() } catch {}
                }
            }
        }
    }
} finally {
    Close-WsState ([ref]$wsState) $pendingCmds 'shutdown'
    try { $listener.Stop() } catch {}
}
