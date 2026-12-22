using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LockboxApprover.Models;
using LockboxApprover.Services;

namespace LockboxApprover;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<LockboxItem> pendingItems = [];
    private readonly HashSet<string> autoAttemptedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer pollTimer = new();
    private readonly DispatcherTimer countdownTimer = new();

    private AppSettings settings = new();
    private IDmsClient? client;
    private PipeHealth? latestHealth;
    private DateTimeOffset? autoApproveEndsUtc;
    private bool isBusy;
    private bool isInitialized;

    public MainWindow()
    {
        InitializeComponent();
        PendingGrid.ItemsSource = pendingItems;

        settings = SettingsStore.Load();
        ApplySettingsToUi();
        BuildClient();

        pollTimer.Tick += async (_, _) => await PollCycleAsync();
        countdownTimer.Interval = TimeSpan.FromSeconds(10);
        countdownTimer.Tick += (_, _) => UpdateAutoApproveCountdown();
        countdownTimer.Start();

        ConfigurePollTimer();
        isInitialized = true;

        Loaded += async (_, _) => await InitialLoadAsync();
        Closing += (_, _) => Cleanup();
    }

    private void ApplySettingsToUi()
    {
        ApproverBox.Text = settings.ApproverAlias;
        EnvBox.Text = settings.Environment;
        CommentBox.Text = settings.ApproveComment;
        WhitelistBox.Text = settings.WhitelistAliases;

        SelectComboByTag(LookbackCombo, settings.LookbackHours.ToString());
        SelectComboByTag(PollIntervalCombo, settings.PollIntervalSeconds.ToString());
    }

    private void ReadUiIntoSettings()
    {
        settings.ApproverAlias = ApproverBox.Text.Trim();
        settings.Environment = EnvBox.Text.Trim();
        settings.ApproveComment = CommentBox.Text.Trim();
        settings.WhitelistAliases = WhitelistBox.Text.Trim();
        settings.LookbackHours = GetSelectedTagInt(LookbackCombo, 72);
        settings.PollIntervalSeconds = GetSelectedTagInt(PollIntervalCombo, 60);
    }

    private void BuildClient()
    {
        (client as IDisposable)?.Dispose();
        bool useLocal = string.Equals(settings.TransportMode, "Local", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(settings.TransportMode, "Auto", StringComparison.OrdinalIgnoreCase)
                && LocalDmsClient.IsLocalPipeEnvironment());

        if (useLocal)
        {
            client = new LocalDmsClient();
        }
        else
        {
            client = new TunnelDmsClient(settings.PsTunnelConfigPath, settings.AgentId);
        }

        TransportBadgeText.Text = $"[{client.TransportName}]";
    }

    private async Task InitialLoadAsync()
    {
        Log($"启动完成，通道：{client?.TransportName}。审计日志：{StoragePaths.AuditFile}");
        await RefreshHealthAsync();
        if (latestHealth is { PipeRunning: true, NeedsPin: false })
        {
            await RefreshPendingAsync(runAutoApprove: false);
        }
    }

    private void ConfigurePollTimer()
    {
        pollTimer.Stop();
        int seconds = GetSelectedTagInt(PollIntervalCombo, 60);
        if (seconds > 0)
        {
            pollTimer.Interval = TimeSpan.FromSeconds(seconds);
            pollTimer.Start();
        }
    }

    private async Task PollCycleAsync()
    {
        if (isBusy)
        {
            return;
        }
        UpdateAutoApproveCountdown();
        await RefreshHealthAsync();
        if (latestHealth is { PipeRunning: true, NeedsPin: false })
        {
            await RefreshPendingAsync(runAutoApprove: AutoApproveToggle.IsChecked == true);
        }
    }

    private async Task RefreshHealthAsync()
    {
        if (client is null || isBusy)
        {
            return;
        }
        SetBusy(true);
        try
        {
            latestHealth = await client.CheckHealthAsync(CancellationToken.None);
            RenderHealth(latestHealth);
        }
        catch (Exception ex)
        {
            Log($"检查状态失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderHealth(PipeHealth health)
    {
        string checkedLocal = health.CheckedAtUtc.ToLocalTime().ToString("HH:mm:ss");
        if (!health.TunnelReachable)
        {
            SetHealthVisual("#CF222E", "#FFEBE9", "PS Tunnel 未连接",
                $"{health.Error}（检查时间 {checkedLocal}）");
            return;
        }
        if (!health.AgentConnected)
        {
            SetHealthVisual("#CF222E", "#FFEBE9", "SAW Agent 离线",
                $"{health.Error}（检查时间 {checkedLocal}）");
            return;
        }
        if (!health.PipeRunning)
        {
            SetHealthVisual("#CF222E", "#FFEBE9", "Torus PROD DMS Pipe 未运行",
                $"请点击右侧「拉起 Pipe」启动（检查时间 {checkedLocal}）");
            return;
        }

        if (!health.TicketAuthenticated || (health.TicketRemainingMinutes.HasValue && health.TicketRemainingMinutes <= 0))
        {
            SetHealthVisual("#CF222E", "#FFEBE9",
                $"Torus DAuth 票据已过期 / 未登录（需重新输入 PIN）",
                $"Pipe PID={health.PipePid} | Client={health.ClientVersion} | 请点击「验证 PIN」并在 SAW 弹框中输入 SmartCard PIN（检查 {checkedLocal}）");
            return;
        }

        double mins = health.TicketRemainingMinutes ?? 0;
        string remainText = FormatMinutes(mins);
        string expLocal = health.TicketExpiresUtc.HasValue
            ? health.TicketExpiresUtc.Value.ToLocalTime().ToString("MM-dd HH:mm")
            : "-";

        if (mins <= 30)
        {
            SetHealthVisual("#BF8700", "#FFF8C5",
                $"Torus 票据即将过期 · 剩余 {remainText}（{expLocal} 到期）",
                $"Pipe PID={health.PipePid} | User={health.UserAlias} | Client={health.ClientVersion} | 建议尽快续期 PIN（检查 {checkedLocal}）");
        }
        else
        {
            SetHealthVisual("#1A7F37", "#FFFFFF",
                $"Torus Client 正常 · 免 PIN 剩余 {remainText}（{expLocal} 到期）",
                $"Pipe PID={health.PipePid} | User={health.UserAlias} | Client={health.ClientVersion} | 上次探活 {checkedLocal}");
        }
    }

    private void SetHealthVisual(string dotHex, string bgHex, string title, string detail)
    {
        HealthDot.Fill = BrushFromHex(dotHex);
        HealthBanner.Background = BrushFromHex(bgHex);
        HealthTitleText.Text = title;
        HealthDetailText.Text = detail;
    }

    private async Task RefreshPendingAsync(bool runAutoApprove)
    {
        if (client is null || isBusy)
        {
            return;
        }
        ReadUiIntoSettings();
        QueryOptions opts = BuildQueryOptions();
        if (string.IsNullOrWhiteSpace(opts.Approver))
        {
            Log("请先在下方填写 Approver Alias 并点击「保存配置」。");
            return;
        }
        SetBusy(true);
        try
        {
            Log($"正在查询 {opts.Environment} 待审批列表（Approver={opts.Approver}, 回溯 {opts.LookbackHours}h）...");
            IReadOnlyList<LockboxItem> items = await client.ListPendingAsync(opts, CancellationToken.None);
            HashSet<string> whitelist = settings.GetWhitelistSet();

            pendingItems.Clear();
            int whitelistCount = 0;
            foreach (LockboxItem item in items)
            {
                item.IsWhitelisted = whitelist.Contains(item.Requestor);
                if (item.IsWhitelisted)
                {
                    whitelistCount++;
                }
                pendingItems.Add(item);
            }

            PendingSummaryText.Text = $"待审批：{pendingItems.Count} 条（白名单：{whitelistCount} 条）";
            Log($"查询完成：共 {pendingItems.Count} 条 Pending，其中白名单命中 {whitelistCount} 条。");
        }
        catch (Exception ex)
        {
            Log($"拉取待审批列表失败：{ex.Message}");
            if (ex.Message.Contains("PIN", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Expired", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                Log("提示：DAuth 票据可能已过期，请点击顶部「检查状态」或「验证 PIN」。");
            }
            return;
        }
        finally
        {
            SetBusy(false);
        }

        if (runAutoApprove && AutoApproveToggle.IsChecked == true)
        {
            await RunAutoApprovePassAsync();
        }
    }

    private async Task RunAutoApprovePassAsync()
    {
        if (client is null || isBusy)
        {
            return;
        }
        UpdateAutoApproveCountdown();
        if (AutoApproveToggle.IsChecked != true)
        {
            return;
        }

        HashSet<string> whitelist = settings.GetWhitelistSet();
        List<LockboxItem> targets = pendingItems
            .Where(i => whitelist.Contains(i.Requestor)
                && !string.Equals(i.Requestor, settings.ApproverAlias, StringComparison.OrdinalIgnoreCase)
                && !autoAttemptedIds.Contains(i.RequestId))
            .ToList();

        if (targets.Count == 0)
        {
            return;
        }

        Log($"[自动审批] 命中 {targets.Count} 条白名单待审批请求，开始顺序 Approve...");
        await ApproveBatchAsync(targets, "Auto");
    }

    private async Task ApproveBatchAsync(IReadOnlyList<LockboxItem> targets, string mode)
    {
        if (client is null || targets.Count == 0 || isBusy)
        {
            return;
        }
        ReadUiIntoSettings();
        SetBusy(true);
        int okCount = 0;
        var succeededIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (LockboxItem item in targets)
            {
                if (string.Equals(mode, "Auto", StringComparison.OrdinalIgnoreCase))
                {
                    autoAttemptedIds.Add(item.RequestId);
                }

                item.ActionState = "审批中...";
                Log($"[{mode}] 正在 Approve {item.RequestId}（{item.Requestor} / {item.Role}）...");

                ApproveResult res;
                try
                {
                    res = await client.ApproveAsync(
                        item.RequestId, settings.Environment, settings.ApproveComment, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    res = new ApproveResult { RequestId = item.RequestId, Succeeded = false, Message = ex.Message };
                }

                AuditLog.Append(new AuditEntry
                {
                    Mode = mode,
                    RequestId = item.RequestId,
                    Requestor = item.Requestor,
                    Role = item.Role,
                    Environment = settings.Environment,
                    Reason = item.Reason,
                    Succeeded = res.Succeeded,
                    Message = res.Message
                });

                if (res.Succeeded)
                {
                    okCount++;
                    succeededIds.Add(item.RequestId);
                    item.ActionState = "已批准";
                    Log($"[{mode}] ✅ 已批准 {item.RequestId}（{item.Requestor}）");
                }
                else
                {
                    item.ActionState = "失败";
                    Log($"[{mode}] ❌ 失败 {item.RequestId}：{res.Message}");
                }
            }

            for (int i = pendingItems.Count - 1; i >= 0; i--)
            {
                if (succeededIds.Contains(pendingItems[i].RequestId))
                {
                    pendingItems.RemoveAt(i);
                }
            }

            int wlCount = pendingItems.Count(i => i.IsWhitelisted);
            PendingSummaryText.Text = $"待审批：{pendingItems.Count} 条（白名单：{wlCount} 条）";
            Log($"[{mode}] 本轮完成：成功 {okCount} / {targets.Count}。");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private QueryOptions BuildQueryOptions() => new()
    {
        Approver = ApproverBox.Text.Trim(),
        Environment = string.IsNullOrWhiteSpace(EnvBox.Text) ? "TRS" : EnvBox.Text.Trim(),
        LookbackHours = GetSelectedTagInt(LookbackCombo, 72)
    };

    private async void CheckHealthBtn_Click(object sender, RoutedEventArgs e) => await RefreshHealthAsync();

    private async void LaunchPipeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (client is null || isBusy)
        {
            return;
        }
        SetBusy(true);
        try
        {
            Log("正在拉起 SAW 上的 PROD DMS Pipe Server（最多等待 45s）...");
            latestHealth = await client.LaunchPipeAsync(CancellationToken.None);
            RenderHealth(latestHealth);
            Log(latestHealth.PipeRunning
                ? $"Pipe Server 已就绪（PID={latestHealth.PipePid}）。"
                : $"拉起后仍未检测到 Pipe：{latestHealth.Error}");
        }
        catch (Exception ex)
        {
            Log($"拉起 Pipe 失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void TriggerPinBtn_Click(object sender, RoutedEventArgs e)
    {
        if (client is null || isBusy)
        {
            return;
        }
        ReadUiIntoSettings();
        QueryOptions opts = BuildQueryOptions();
        if (string.IsNullOrWhiteSpace(opts.Approver))
        {
            Log("请先填写 Approver Alias 后再触发 PIN 验证。");
            return;
        }
        SetBusy(true);
        try
        {
            Log("正在触发认证请求（如票据已过期，请在 SAW 窗口输入 SmartCard PIN，超时 120s）...");
            ApproveResult res = await client.TriggerPinPromptAsync(opts, CancellationToken.None);
            Log(res.Succeeded ? "PIN 验证完成。" : $"验证返回：{res.Message}");
        }
        catch (Exception ex)
        {
            Log($"触发 PIN 验证失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshHealthAsync();
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) =>
        await RefreshPendingAsync(runAutoApprove: false);

    private async void RowApproveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LockboxItem item })
        {
            return;
        }
        await ApproveBatchAsync([item], "Manual");
    }

    private async void ApproveSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        List<LockboxItem> selected = pendingItems.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先勾选至少一条待审批请求。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await ApproveBatchAsync(selected, "Manual");
    }

    private void SelectWhitelistBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (LockboxItem item in pendingItems)
        {
            item.IsSelected = item.IsWhitelisted;
        }
    }

    private void ClearSelectionBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (LockboxItem item in pendingItems)
        {
            item.IsSelected = false;
        }
    }

    private void SaveSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        ReadUiIntoSettings();
        SettingsStore.Save(settings);
        HashSet<string> whitelist = settings.GetWhitelistSet();
        int wlCount = 0;
        foreach (LockboxItem item in pendingItems)
        {
            item.IsWhitelisted = whitelist.Contains(item.Requestor);
            if (item.IsWhitelisted)
            {
                wlCount++;
            }
        }
        PendingGrid.Items.Refresh();
        PendingSummaryText.Text = $"待审批：{pendingItems.Count} 条（白名单：{wlCount} 条）";
        Log($"配置已保存到 {StoragePaths.SettingsFile}（白名单 {whitelist.Count} 人）。");
    }

    private void OpenAuditBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(StoragePaths.AuditFile))
        {
            File.WriteAllText(StoragePaths.AuditFile, string.Empty);
        }
        Process.Start(new ProcessStartInfo { FileName = StoragePaths.AuditFile, UseShellExecute = true });
    }

    private async void AutoApproveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!isInitialized)
        {
            return;
        }
        if (AutoApproveToggle.IsChecked == true)
        {
            ReadUiIntoSettings();
            HashSet<string> whitelist = settings.GetWhitelistSet();
            if (whitelist.Count == 0)
            {
                MessageBox.Show("白名单为空，禁止开启自动 Approve。请先填写白名单 Alias。",
                    "安全护栏", MessageBoxButton.OK, MessageBoxImage.Warning);
                AutoApproveToggle.IsChecked = false;
                return;
            }

            int durationMin = GetSelectedTagInt(AutoDurationCombo, 60);
            autoApproveEndsUtc = durationMin > 0 ? DateTimeOffset.UtcNow.AddMinutes(durationMin) : null;
            autoAttemptedIds.Clear();
            UpdateAutoApproveCountdown();
            Log($"已开启授权自动 Approve（白名单：{string.Join(", ", whitelist)}）。");

            if (pendingItems.Count > 0)
            {
                await RunAutoApprovePassAsync();
            }
        }
        else
        {
            autoApproveEndsUtc = null;
            UpdateAutoApproveCountdown();
            Log("已关闭自动 Approve，切回手动模式。");
        }
    }

    private void AutoDurationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!isInitialized || AutoApproveToggle.IsChecked != true)
        {
            return;
        }
        int durationMin = GetSelectedTagInt(AutoDurationCombo, 60);
        autoApproveEndsUtc = durationMin > 0 ? DateTimeOffset.UtcNow.AddMinutes(durationMin) : null;
        UpdateAutoApproveCountdown();
    }

    private void PollIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!isInitialized)
        {
            return;
        }
        ConfigurePollTimer();
        int seconds = GetSelectedTagInt(PollIntervalCombo, 60);
        Log(seconds > 0 ? $"自动轮询间隔已设为 {seconds} 秒。" : "已切为手动刷新。");
    }

    private void UpdateAutoApproveCountdown()
    {
        if (AutoApproveToggle.IsChecked != true)
        {
            AutoStatusPill.Background = BrushFromHex("#F3F4F6");
            AutoStatusText.Foreground = BrushFromHex("#57606A");
            AutoStatusText.Text = "已关闭（仅手动）";
            return;
        }

        if (autoApproveEndsUtc.HasValue)
        {
            double remainMin = (autoApproveEndsUtc.Value - DateTimeOffset.UtcNow).TotalMinutes;
            if (remainMin <= 0)
            {
                AutoApproveToggle.IsChecked = false;
                Log("自动 Approve 授权时限已到，已自动切回手动模式。");
                return;
            }
            AutoStatusPill.Background = BrushFromHex("#DAFBE1");
            AutoStatusText.Foreground = BrushFromHex("#116329");
            AutoStatusText.Text = $"自动审批开启 · 剩余 {FormatMinutes(remainMin)}";
        }
        else
        {
            AutoStatusPill.Background = BrushFromHex("#DAFBE1");
            AutoStatusText.Foreground = BrushFromHex("#116329");
            AutoStatusText.Text = "自动审批开启（本次会话）";
        }
    }

    private void SetBusy(bool busy)
    {
        isBusy = busy;
        CheckHealthBtn.IsEnabled = !busy;
        LaunchPipeBtn.IsEnabled = !busy;
        TriggerPinBtn.IsEnabled = !busy;
        RefreshBtn.IsEnabled = !busy;
        ApproveSelectedBtn.IsEnabled = !busy;
    }

    private void Log(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        Dispatcher.Invoke(() =>
        {
            LogBox.AppendText(line);
            LogBox.ScrollToEnd();
        });
    }

    private static string FormatMinutes(double minutes)
    {
        int total = Math.Max(0, (int)Math.Round(minutes));
        int h = total / 60;
        int m = total % 60;
        return h > 0 ? $"{h}h {m:D2}m" : $"{m}m";
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    private static int GetSelectedTagInt(ComboBox combo, int fallback)
    {
        if (combo.SelectedItem is ComboBoxItem { Tag: string s } && int.TryParse(s, out int val))
        {
            return val;
        }
        return fallback;
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (object obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private void Cleanup()
    {
        pollTimer.Stop();
        countdownTimer.Stop();
        ReadUiIntoSettings();
        SettingsStore.Save(settings);
        (client as IDisposable)?.Dispose();
    }
}
