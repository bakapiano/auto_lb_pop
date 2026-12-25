# auto_lb_pop

Lightweight Windows desktop tools + Azure Logic App (Bicep) for two daily approval workflows:

1. **PR Torus Proof-of-Presence (`[pop] <PR link>`)** — listens to specified Microsoft Teams group chats via Azure Logic Apps, enqueues requests into an Entra-only Azure Storage Queue, and uses a zero-registry local Edge extension bridge (**EdgePipe**) to open the PR, click **Proof of presence → Torus**, and pick your debug account so you only enter your SmartCard PIN.
2. **Torus Lockbox Approver** — standalone single-file WPF desktop app (`LockboxApprover.exe`) that monitors your Torus DAuth ticket / PIN expiration over the local Named Pipe (`\\.\pipe\TorusProdDmsPipe`) or PS Tunnel, lists pending Lockbox requests, supports one-click manual approval, and offers time-boxed, whitelist-guarded auto-approval with JSONL audit logging.

> **Security note**: This repository contains zero secrets, tenant IDs, subscription IDs, chat IDs, email addresses, or static storage keys. All runtime configuration lives either in your Azure deployment parameters (`parameters.local.json`, gitignored) or locally under `%LOCALAPPDATA%\<AppName>\settings.json`.

---

## Repository Layout

```text
auto_lb_pop/
├── infra/
│   └── pr-pop-listener/
│       ├── main.bicep              # Storage Account (Entra-only) + Queue + RBAC + Logic App
│       ├── parameters.example.json # Template parameter file (copy to parameters.local.json)
│       └── deploy.ps1              # One-command Azure deployment helper
└── src/
    ├── EdgePipe/                   # Zero-registry Edge MV3 extension + pure PowerShell WS bridge
    │   ├── extension/              # Unpacked MV3 extension (scoped host_permissions, no alarms)
    │   ├── Setup-EdgePipe.ps1      # Generates random token.txt and extension/config.js
    │   ├── Start-EdgePipeBridge.ps1 # Pure PowerShell TcpListener (127.0.0.1:18765), zero Add-Type/csc
    │   ├── Start-EdgePipeBridge.cmd
    │   ├── Invoke-EdgePipe.ps1
    │   └── Pop-Pr.ps1
    ├── PrPopAssistant/             # Single-file WPF app: polls Storage Queue -> triggers EdgePipe PoP
    └── LockboxApprover/            # Single-file WPF app: Torus Lockbox pending list + PIN monitor + auto-approve
```

---

## 1. PR Torus PoP Workflow (`[pop] <PR link>`)

### Architecture

```text
Teams Group Chat ("[pop] https://...")
        │
        ▼
Azure Logic App (la-pr-pop-listener)   ── System-Assigned Managed Identity (RBAC) ──►  Azure Storage Queue (pop-requests)
                                                                                                │
                                                                          Entra Bearer Token    │  (allowSharedKeyAccess=false)
                                                                          (via `az` CLI)        ▼
                                                                                       PrPopAssistant.exe
                                                                                                │
                                                                             Localhost / PS Tunnel (127.0.0.1:18765)
                                                                                                ▼
                                                                                EdgePipe Bridge ◄── WS ──► Edge MV3 Extension
                                                                                                              │
                                                                                                              ▼
                                                                                     Opens PR -> Proof of presence -> Torus
                                                                                     -> Selects account -> OS SmartCard PIN UI
```

### 1.1 Deploy Infrastructure (Bicep)

Copy `infra/pr-pop-listener/parameters.example.json` to `infra/pr-pop-listener/parameters.local.json` and fill in your Azure resource names, Teams chat ID(s), and allowed PR host(s), then run:

```powershell
az login
.\infra\pr-pop-listener\deploy.ps1 `
    -SubscriptionId "<your-subscription-id>" `
    -ResourceGroup "<your-resource-group>" `
    -ParametersFile ".\infra\pr-pop-listener\parameters.local.json"
```

After deployment:
- If you created a new Teams API connection (`createTeamsConnection: true`), open it in Azure Portal and click **Authorize** once with your Teams account.
- Copy the output `queueUrl` (e.g., `https://<storage-account>.queue.core.windows.net/pop-requests`) into `PrPopAssistant.exe`.
- Make sure your user account has the **Storage Queue Data Contributor** role on the storage account (set `ownerAadObjectId` in your parameters file to assign it automatically).

### 1.2 Set Up EdgePipe on the Browser Machine (Zero Registry)

Copy `src/EdgePipe/` to the machine running Edge (e.g., `%USERPROFILE%\Desktop\EdgePipe`), then:

```powershell
cd "$env:USERPROFILE\Desktop\EdgePipe"
.\Setup-EdgePipe.ps1 -DefaultAccountEmail "<your-debug-account-email>"
```

1. Open `edge://extensions/`, enable **Developer mode**, click **Load unpacked**, and select `EdgePipe\extension`.
2. Double-click `Start-EdgePipeBridge.cmd` (runs a local `127.0.0.1:18765` bridge with zero registry edits and no admin privileges).
3. Click the EdgePipe extension icon in Edge and verify status shows **Connected** (`ON` badge).

#### Recommended Edge Setting: Disable Page Preloading (Fixes Intermittent "Select a certificate" Re-Prompts)

If Edge repeatedly re-prompts **Select a certificate** on `*.certauth.login.microsoftonline.com` even after you already selected your SmartCard certificate in the same browser session:

- Open `edge://settings/` → search **Preload pages** (under **System and performance → Performance → General**).
- Turn **OFF** **Preload pages for faster browsing and searching** (sets `net.network_prediction_options = 2`).

**Why:** Edge's speculative preconnect (`is_preconnect: true`) opens 2 parallel TLS connections to the mTLS `certauth` endpoint at the exact same millisecond as the real `POST` request (often via different PAC proxy nodes). Because a physical SmartCard/YubiKey signs serially, concurrent `CNG: Microsoft Smart Card Key Storage Provider` calls collide and fail with `ERR_SSL_CLIENT_AUTH_SIGNATURE_FAILED (-141)`. Whenever a preconnect wins the card lock ahead of the real `POST`, Chromium's `HandleSSLClientAuthError` evicts the host from `SSLClientAuthCache` and re-prompts the certificate picker. Disabling page preloading eliminates the race so cached certificate selections remain stable across the browser session.

> **Tip:** If you ever accidentally click **Cancel** on the certificate picker, Edge caches a negative choice (`No certificate detected` / `AADSTS500192`) in memory for the session; run `edge://restart` to clear it.

### 1.3 Build `PrPopAssistant.exe`

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows and `az login` for Entra Storage Queue access:

```powershell
dotnet publish .\src\PrPopAssistant\PrPopAssistant.csproj -c Release -r win-x64 -o .\src\PrPopAssistant\publish
```

Launch `PrPopAssistant.exe`, paste your `queueUrl` and `AccountEmail`, and click **保存配置**. When anyone posts `[pop] <PR URL>` in the monitored Teams chat, the Logic App enqueues the PR, replies in Teams, and `PrPopAssistant.exe` drives Edge straight to your SmartCard PIN dialog.

---

## 2. Torus Lockbox Approver (`LockboxApprover.exe`)

### Features
- **Live Torus Client / PIN status**: Checks `\\.\pipe\TorusProdDmsPipe` (directly on the machine or remotely through PS Tunnel) and displays DAuth ticket remaining time / expiry warning.
- **One-click recovery**: Launch the Pipe Server or trigger a SmartCard PIN renewal prompt directly from the app.
- **Pending Lockbox table**: Filters by approver, environment (`TRS`), and lookback window, highlighting whitelisted requestors.
- **Guarded Auto-Approve**: Disabled by default; refuses to enable when the whitelist is empty; supports configurable time limits (`30m` / `1h` / `2h` / `4h` / session); never self-approves; records every decision to `%LOCALAPPDATA%\LockboxApprover\audit.jsonl`.

### Build `LockboxApprover.exe`

```powershell
dotnet publish .\src\LockboxApprover\LockboxApprover.csproj -c Release -r win-x64 -o .\src\LockboxApprover\publish
```

Launch `LockboxApprover.exe`, fill in your **Approver Alias** and **Whitelist Aliases**, and click **保存配置** (stored locally in `%LOCALAPPDATA%\LockboxApprover\settings.json`).
