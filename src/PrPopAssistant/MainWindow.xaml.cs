using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PrPopAssistant.Models;
using PrPopAssistant.Services;

namespace PrPopAssistant;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<PopRequest> requests = [];
    private readonly HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly QueueClient queueClient = new();
    private readonly EdgePipeClient pipeClient = new();
    private readonly DispatcherTimer pollTimer = new();

    private AppSettings settings = new();
    private bool isBusy;
    private bool isInitialized;

    public MainWindow()
    {
        InitializeComponent();
        RequestsGrid.ItemsSource = requests;

        settings = SettingsStore.Load();
        QueueUrlBox.Text = settings.QueueUrl;
        AccountEmailBox.Text = settings.AccountEmail;
        AutoPopToggle.IsChecked = settings.AutoPopEnabled;
        SelectComboByTag(PollCombo, settings.PollIntervalSeconds.ToString());

        pollTimer.Tick += async (_, _) => await PollQueueAsync();
        ConfigurePollTimer();
        isInitialized = true;

        Loaded += async (_, _) => await InitialLoadAsync();
        Closing += (_, _) => Cleanup();
    }

    private async Task InitialLoadAsync()
    {
        Log($"启动完成。配置文件：{SettingsStore.SettingsFile}");
        await RefreshHealthAsync();
        if (!string.IsNullOrWhiteSpace(settings.QueueUrl))
        {
            await PollQueueAsync();
        }
        else
        {
            Log("请填写 Storage Queue URL（由 infra/pr-pop-listener/main.bicep 输出）并点击「保存配置」。");
        }
    }

    private void ConfigurePollTimer()
    {
        pollTimer.Stop();
        int sec = GetSelectedTagInt(PollCombo, 10);
        if (sec > 0)
        {
            pollTimer.Interval = TimeSpan.FromSeconds(sec);
            pollTimer.Start();
        }
    }

    private void ReadUiIntoSettings()
    {
        settings.QueueUrl = QueueUrlBox.Text.Trim();
        settings.AccountEmail = AccountEmailBox.Text.Trim();
        settings.AutoPopEnabled = AutoPopToggle.IsChecked == true;
        settings.PollIntervalSeconds = GetSelectedTagInt(PollCombo, 10);
    }

    private async Task RefreshHealthAsync()
    {
        if (isBusy)
        {
            return;
        }
        SetBusy(true);
        try
        {
            BridgeHealth h = await pipeClient.CheckHealthAsync(settings, CancellationToken.None);
            RenderHealth(h);
        }
        catch (Exception ex)
        {
            Log($"探活失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderHealth(BridgeHealth h)
    {
        string ts = h.CheckedAtUtc.ToLocalTime().ToString("HH:mm:ss");
        if (!h.Reachable)
        {
            SetHealthVisual("#CF222E", "#FFEBE9", "EdgePipe Bridge 未连接",
                $"{h.Error}（检查 {ts}，可点右侧「拉起 Bridge」）");
            return;
        }
        if (!h.ExtensionConnected)
        {
            SetHealthVisual("#BF8700", "#FFF8C5", "Bridge 在线，但 Edge 扩展未连接",
                $"通道：{h.Transport} | 请在 Edge 中确认 EdgePipe 扩展已加载并点击「连接 / 重连」（检查 {ts}）");
            return;
        }
        string hb = h.LastHeartbeatUtc.HasValue
            ? h.LastHeartbeatUtc.Value.ToLocalTime().ToString("HH:mm:ss")
            : "-";
        SetHealthVisual("#1A7F37", "#FFFFFF", "EdgePipe 就绪 · Edge 扩展已连接",
            $"通道：{h.Transport} | ExtID={h.ExtensionId} | 最近心跳 {hb}");
    }

    private void SetHealthVisual(string dotHex, string bgHex, string title, string detail)
    {
        HealthDot.Fill = BrushFromHex(dotHex);
        HealthBanner.Background = BrushFromHex(bgHex);
        HealthTitleText.Text = title;
        HealthDetailText.Text = detail;
    }

    private async Task PollQueueAsync()
    {
        if (isBusy)
        {
            return;
        }
        ReadUiIntoSettings();
        if (string.IsNullOrWhiteSpace(settings.QueueUrl))
        {
            return;
        }

        SetBusy(true);
        var toAutoPop = new List<PopRequest>();
        try
        {
            IReadOnlyList<PopRequest> batch = await queueClient.DequeueAsync(settings.QueueUrl, CancellationToken.None);
            foreach (PopRequest item in batch)
            {
                string key = string.IsNullOrWhiteSpace(item.RequestKey) ? $"{item.PrUrl}-{item.ReceivedUtc:O}" : item.RequestKey;
                if (!seenKeys.Add(key))
                {
                    continue;
                }
                requests.Insert(0, item);
                Log($"收到 [pop]：{item.SenderName} → {item.Repo} #{item.PrId} ({item.PrUrl})");
                if (settings.AutoPopEnabled)
                {
                    toAutoPop.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"拉取队列出错：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }

        foreach (PopRequest item in toAutoPop)
        {
            await ExecutePopAsync(item);
        }
    }

    private async Task ExecutePopAsync(PopRequest item)
    {
        if (isBusy)
        {
            return;
        }
        ReadUiIntoSettings();
        SetBusy(true);
        item.State = "正在弹出 Torus...";
        try
        {
            Log($"正在触发 PoP：{item.PrUrl}");
            PopOutcome outcome = await pipeClient.PopTorusAsync(settings, item.PrUrl, CancellationToken.None);
            item.State = outcome.Succeeded ? "已弹 PIN 框" : $"失败：{outcome.Message}";
            Log(outcome.Succeeded ? $"✅ {outcome.Message}" : $"❌ {outcome.Message}");
        }
        catch (Exception ex)
        {
            item.State = $"异常：{ex.Message}";
            Log($"❌ PoP 异常：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void CheckHealthBtn_Click(object sender, RoutedEventArgs e) => await RefreshHealthAsync();

    private async void StartBridgeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (isBusy)
        {
            return;
        }
        SetBusy(true);
        try
        {
            Log("正在拉起 EdgePipe Bridge...");
            BridgeHealth h = await pipeClient.StartBridgeAsync(settings, CancellationToken.None);
            RenderHealth(h);
            Log(h.Reachable ? "Bridge 已启动。" : $"Bridge 启动失败：{h.Error}");
        }
        catch (Exception ex)
        {
            Log($"拉起 Bridge 失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void PollNowBtn_Click(object sender, RoutedEventArgs e) => await PollQueueAsync();

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        ReadUiIntoSettings();
        SettingsStore.Save(settings);
        ConfigurePollTimer();
        Log($"配置已保存到 {SettingsStore.SettingsFile}。");
    }

    private void AutoPopToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!isInitialized)
        {
            return;
        }
        ReadUiIntoSettings();
        SettingsStore.Save(settings);
        Log(settings.AutoPopEnabled ? "已开启收到 [pop] 自动触发。" : "已切为手动点击 Pop。");
    }

    private void PollCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!isInitialized)
        {
            return;
        }
        ConfigurePollTimer();
    }

    private async void ManualPopBtn_Click(object sender, RoutedEventArgs e)
    {
        string url = ManualUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            MessageBox.Show("请先输入 PR 链接。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var item = new PopRequest
        {
            RequestKey = $"manual-{Guid.NewGuid():N}",
            PrUrl = url,
            Repo = "Manual",
            PrId = "-",
            SenderName = "Manual"
        };
        requests.Insert(0, item);
        await ExecutePopAsync(item);
    }

    private async void RowPopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PopRequest item })
        {
            await ExecutePopAsync(item);
        }
    }

    private void SetBusy(bool busy)
    {
        isBusy = busy;
        CheckHealthBtn.IsEnabled = !busy;
        StartBridgeBtn.IsEnabled = !busy;
        PollNowBtn.IsEnabled = !busy;
        ManualPopBtn.IsEnabled = !busy;
    }

    private void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}";
        Dispatcher.Invoke(() =>
        {
            LogBox.AppendText(line);
            LogBox.ScrollToEnd();
        });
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
        ReadUiIntoSettings();
        SettingsStore.Save(settings);
        queueClient.Dispose();
        pipeClient.Dispose();
    }
}
