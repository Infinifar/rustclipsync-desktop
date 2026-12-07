using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace RustClipSync;
public sealed partial class MainView : UserControl
{
    private readonly AgentClient agent = new() { Scope = "main" };
    private readonly WindowActivity activity;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private AgentSettings? config;
    private ulong revision, formRevision;
    private bool initialized, updating, busy, closed, running, paused, formLoaded;
    private Task refreshTask = Task.CompletedTask;
    private bool refreshAgain;
    public bool AppearanceCreated { get; private set; }
    public bool SettingsCreated { get; private set; }
    public bool ShortcutsCreated { get; private set; }
    public bool HistoryCreated { get; private set; }
    private string state = "stopped";
    private string? inboxId;
    private bool inboxRevealed;
    private long inboxGeneration;
    private AppearanceSettings appearance = new();
    private static string ConfigPath => Path.Combine(AgentClient.DataPath, "config.json");
    private readonly Window window;
    private Microsoft.UI.Windowing.AppWindow AppWindow => window.AppWindow;
    internal MainView(Window window)
    {
        this.window = window;
        InitializeComponent();
        RecordPages();
        activity = new WindowActivity(window, UpdatePolling);
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        var scale = Math.Max(1, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0);
        var width = Math.Min((int)(860 * scale), area.Width); var height = Math.Min((int)(820 * scale), area.Height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width-width)/2, area.Y + (area.Height-height)/2, width, height));
        SetMinimumWindowSize(scale);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "rustclipsync.ico"));
        try { appearance = AppearanceSettings.Load(); } catch { Show("外观设置无法读取", "暂时采用系统主题。可以在外观页重新保存。", InfoBarSeverity.Warning); }
        Root.ActualThemeChanged += (_, _) => ApplyCaptionTheme();
        ApplyAppearance();
        ReadConfig(); Navigation.SelectedItem = HomeNav;
        Root.Loaded += (_, _) =>
        {
            if (initialized) return;
            initialized = true;
            SetMinimumWindowSize(Root.XamlRoot.RasterizationScale);
            var minimumScale = Root.XamlRoot.RasterizationScale;
            Root.XamlRoot.Changed += (xamlRoot, _) => {
                if (!closed && Math.Abs(xamlRoot.RasterizationScale - minimumScale) > 0.01)
                {
                    minimumScale = xamlRoot.RasterizationScale;
                    SetMinimumWindowSize(minimumScale);
                }
            };
            if (config is not null) { try { AgentClient.Start(); } catch { Show("无法启动后台", "请确认完整安装了 RustClipSync。", InfoBarSeverity.Error); } }
            activity.Update(true);
        };
        timer.Tick += async (_, _) => { if (!activity.IsActive) { activity.Update(true); return; } if (!busy && !agent.IsBusy && !closed) await Refresh(); };
        window.Closed += (_, _) => { closed = true; HideInbox(); timer.Stop(); activity.Dispose(); if (HistoryCreated) HistoryContents.Close(); agent.Close(); };
        window.Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) HideInbox(); };
    }
    private void RecordPages()
    {
        // Enumerate realized children without invoking generated deferred-name
        // getters, which would themselves load the controls being measured.
        RuntimeDiagnostics.Pages(
            PagesHost.Children.OfType<StackPanel>().Any(p => p.Name == "AppearancePage"),
            PagesHost.Children.OfType<StackPanel>().Any(p => p.Name == "SettingsPage"),
            PagesHost.Children.OfType<StackPanel>().Any(p => p.Name == "ShortcutsPage"),
            HistoryPanel.Content is HistoryView);
    }
    private bool CanRefresh => initialized && !closed && activity.IsActive;
    private void UpdatePolling(bool active)
    {
        if (!initialized || closed) return;
        UpdateHistoryActivity();
        if (!active) { timer.Stop(); HideInbox(); RuntimeDiagnostics.Record("polling", "main", "stopped"); return; }
        if (timer.IsEnabled) return;
        timer.Start(); RuntimeDiagnostics.Record("polling", "main", "started");
        _ = Refresh();
    }
    private void UpdateHistoryActivity() { if (HistoryCreated) HistoryContents.SetActive(CanRefresh && ReferenceEquals(Navigation.SelectedItem, HomeNav) && HistoryPanel.IsExpanded); }
    private void EnsurePage(string page)
    {
        var property = page switch {
            "appearance" when !AppearanceCreated => nameof(AppearanceCreated),
            "settings" when !SettingsCreated => nameof(SettingsCreated),
            "shortcuts" when !ShortcutsCreated => nameof(ShortcutsCreated),
            "history" when !HistoryCreated => nameof(HistoryCreated),
            _ => null
        };
        if (property is null) return;
        var previous = updating; updating = true;
        try
        {
            switch (page) { case "appearance": AppearanceCreated = true; break; case "settings": SettingsCreated = true; break; case "shortcuts": ShortcutsCreated = true; break; case "history": HistoryCreated = true; break; }
            Bindings.Update();
            if (page == "appearance")
            {
                ThemeChoice.SelectedIndex = appearance.Theme == "dark" ? 2 : appearance.Theme == "light" ? 1 : 0;
                FontChoice.SelectedIndex = appearance.FontSize == 18 ? 2 : appearance.FontSize == 16 ? 1 : 0;
                TrayMaterialChoice.SelectedIndex = appearance.TrayAcrylic ? 1 : 0;
            }
            RecordPages();
        }
        finally { updating = previous; }
    }
    private void SetMinimumWindowSize(double scale)
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Ceiling(480 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling(420 * scale);
        }
    }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    private void Show(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    { if (closed) return; Notice.Title = title; Notice.Message = message; Notice.Severity = severity; Notice.IsOpen = true; }
    private void Error(Exception error)
    {
        var code = error is AgentError known ? known.Code : "unavailable";
        RuntimeDiagnostics.Record("ui-error", "main", code);
        Show("操作未完成", code switch {
            "direction_superseded" => "方向会话已被更新或撤销，自动同步已停止。请明确重新选择方向或重新配对。",
            "protocol_unsupported" => "协议版本不匹配，请升级服务端和客户端。",
            "revocation_unconfirmed" => "旧方向会话的撤销尚未确认，原配对已保留。请联网后重试。",
            "direction_unconfirmed" => "本地方向已保存，服务端尚未确认。接收保持关闭，请检查网络后重试。",
            "direction_blocked" => "当前方向或暂停状态不允许此操作。",
            "credentials" => "设备凭据无效，请在设置中输入密码重新配对。",
            "re_pair" => "服务端状态或设备身份已变更，请重新配对。",
            "conflict" => "另一端已经有更新。请明确选择发送本机内容或接收远端内容。",
            "settings_changed" => "设置已被托盘或其他窗口更改，请重新载入后再保存。",
            "expired" => "待发送内容已经过期，请主动重新发送或接收。",
            "storage_error" or "needs_restart" => "本地状态不可用，已停止自动操作。请退出后台并检查本地数据，再重新启动。",
            "clipboard_error" => "剪贴板暂时不可用或被其他应用占用，请稍后重试。",
            "shortcut_conflict" => "快捷键已被系统或其他应用占用，原有绑定与设置已保留。请换一个组合。",
            "invalid_filter" => "正则表达式无效，或超过 32 条、每条 512 字节的限制。",
            "invalid_request" => "请检查数值范围、过滤规则、条目是否仍然存在，以及收藏是否超过 50 条。",
            "history_error" => "本地历史无法读取或保存。同步状态没有被清空，可备份数据后手动清空历史。",
            "operation_unconfirmed" => "暂时无法确认操作结果。请刷新状态，避免重复发送同一操作。",
            "busy" => "后台正在处理其他操作，请稍后再试。",
            _ => "请检查后台是否已启动，以及服务端地址、网络、证书与本地权限。"
        }, InfoBarSeverity.Error);
    }
    private void SetBusy(bool value)
    {
        busy = value;
        Navigation.IsEnabled = !value;
        if (SettingsCreated) { ConnectButton.IsEnabled = !value; SaveSettingsButton.IsEnabled = !value && running; }
        PushButton.IsEnabled = !value && running && config is not null && !config.Paused && config.Direction != "download";
        PullButton.IsEnabled = !value && running && config is not null && !config.Paused && config.Direction != "upload";
        PauseButton.IsEnabled = !value; StopButton.IsEnabled = !value && running;
        DirectionBox.IsEnabled = !value && running;
        HistoryPanel.IsEnabled = !value && running;
        if (ShortcutsCreated) SaveShortcutsButton.IsEnabled = !value && running && config is not null;
        InboxControls();
    }
    private async Task<bool> Confirm(string title, string message, string action)
    {
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = message, PrimaryButtonText = action, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, RequestedTheme = Root.RequestedTheme };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private void Navigation_Loaded(object sender, RoutedEventArgs e)
    {
        // Keep the stock NavigationView and its overflow behavior. Only its
        // top menu strip should shrink to its content and sit in the center;
        // the page content must continue stretching to the window width.
        Navigation.ApplyTemplate();
        static Grid? FindTopGrid(DependencyObject parent)
        {
            if (parent is Grid grid && grid.Name == "TopNavGrid") return grid;
            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var found = FindTopGrid(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i));
                if (found is not null) return found;
            }
            return null;
        }
        if (FindTopGrid(Navigation) is not { } topGrid) return;
        topGrid.HorizontalAlignment = HorizontalAlignment.Center;
        foreach (var column in topGrid.ColumnDefinitions)
        {
            if (!column.Width.IsStar) continue;
            column.MinWidth = 0;
            column.Width = GridLength.Auto;
        }
    }
    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (HomePage is null) return;
        var page = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "home";
        EnsurePage(page);
        if (page != "home") HideInbox();
        HomePage.Visibility = page == "home" ? Visibility.Visible : Visibility.Collapsed;
        if (AppearanceCreated) AppearancePage.Visibility = page == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsCreated) SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        if (ShortcutsCreated) ShortcutsPage.Visibility = page == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "shortcuts" && initialized) LoadShortcuts();
        if (page == "settings" && initialized) { LoadForm(); ReadStartup(); }
        if (page != "settings" && SettingsCreated) PasswordBox.Password = "";
        UpdateHistoryActivity(); SetBusy(busy);
        if (initialized) DispatcherQueue.TryEnqueue(() => {
            if (closed) return;
            PageScroll.ChangeView(null, 0, null, true);
            if (Notice.Severity is InfoBarSeverity.Success or InfoBarSeverity.Informational) Notice.IsOpen = false;
        });
    }
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => Navigation.SelectedItem = SettingsNav;
    private void ReadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            if (new FileInfo(ConfigPath).Length > 65536) throw new IOException();
            config = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllBytes(ConfigPath), AgentClient.Json) ?? throw new IOException();
        }
        catch { Show("无法读取配对配置", "请检查本地目录权限；不要删除加密状态来掩盖错误。", InfoBarSeverity.Error); }
    }
    private void LoadForm()
    {
        if (!SettingsCreated) return;
        updating = true;
        try
        {
            var c = config ?? new AgentSettings();
            ServerBox.Text = c.Server; UserBox.Text = c.User; PasswordBox.Password = "";
            SensitiveToggle.IsOn = c.AllowSensitive; AutoSensitiveToggle.IsOn = c.AutoApplySensitive;
            AutoSensitiveToggle.IsEnabled = c.AllowSensitive; IntervalBox.Value = c.IntervalSec;
            FilterBox.SelectedIndex = c.Filter.Mode == "whitelist" ? 2 : c.Filter.Mode == "blacklist" ? 1 : 0;
            PatternsBox.Text = string.Join("\n", c.Filter.Patterns); FilterDownloads.IsOn = c.Filter.Downloads;
            HistoryToggle.IsOn = c.History.Enabled; HistoryLimitBox.Value = c.History.Limit; HistoryDaysBox.Value = c.History.Days;
            DirectionBox.SelectedIndex = c.Direction == "download" ? 2 : c.Direction == "upload" ? 1 : 0;
            formLoaded = config is not null; formRevision = revision;
        }
        finally { updating = false; }
    }
    private Task Refresh()
    {
        if (!CanRefresh) return Task.CompletedTask;
        if (!refreshTask.IsCompleted) { refreshAgain = true; return refreshTask; }
        refreshTask = RefreshLoop();
        return refreshTask;
    }
    private async Task RefreshLoop()
    {
        do
        {
            refreshAgain = false;
            await RefreshCore();
        } while (refreshAgain && CanRefresh);
    }
    private async Task RefreshCore()
    {
        using var process = AgentClient.Find(); running = process is not null;
        if (!running)
        {
            InboxMetadata(null, "后台未启动，暂时无法读取收件项");
            state = "stopped"; StateText.Text = config is null ? "尚未配置连接" : "后台未启动";
            PauseButton.Content = config is null ? "配置连接" : "启动同步";
            ServerText.Text = $"服务端：{config?.Server ?? "尚未配置"}";
            SetBusy(busy); return;
        }
        try
        {
            var snapshot = await agent.Call("getStatus"); if (!CanRefresh) return;
            state = snapshot.GetProperty("state").GetString() ?? "connecting";
            paused = snapshot.GetProperty("paused").GetBoolean();
            config = snapshot.GetProperty("config").Deserialize<AgentSettings>(AgentClient.Json)!;
            revision = snapshot.GetProperty("configRevision").GetUInt64();
            if (formRevision == 0) formRevision = revision;
            StateText.Text = state switch { "direction_superseded" => "方向会话已更新或撤销，请明确重新选择方向", "revocation_unconfirmed" => "旧会话撤销尚未确认", "direction_blocked" => "当前方向不允许此操作", "protocol_unsupported" => "协议版本不匹配，请升级客户端和服务端", "direction_unconfirmed" => "方向尚未获服务端确认", "connected" => "已连接 · 实时同步", "connecting" => "正在连接", "paused" => "已暂停自动同步", "offline" => "网络未连接", "credentials" => "设备凭据无效", "conflict" => "同步存在冲突", "expired" => "待发送内容已过期", "re_pair" => "需要重新配对", "storage_error" => "本地加密状态不可用", "clipboard_error" => "剪贴板暂时不可用", "stopping" => "后台正在退出", _ => "正在启动" };
            ServerText.Text = $"服务端：{config.Server}";
            var device = snapshot.GetProperty("deviceId").GetString(); DeviceText.Text = $"设备：{(string.IsNullOrEmpty(device) ? "正在读取" : device)}";
            var timestamp = snapshot.GetProperty("lastSync").GetInt64();
            LastSyncText.Text = timestamp == 0 ? "最近同步：本次运行尚未同步" : $"最近同步：{Time(timestamp)}";
            PendingText.Visibility = snapshot.GetProperty("pending").GetBoolean() ? Visibility.Visible : Visibility.Collapsed;
            InboxMetadata(snapshot.GetProperty("inbox"));
            PauseButton.Content = paused ? "恢复" : "暂停";
            updating = true; DirectionBox.SelectedIndex = config.Direction == "download" ? 2 : config.Direction == "upload" ? 1 : 0; updating = false;
            if (!formLoaded) LoadForm();
            if (ShortcutsCreated) ShortcutState.Text = snapshot.TryGetProperty("shortcutError", out var hotkeyError) && hotkeyError.GetBoolean() ? "快捷键注册失败，可能已被占用。请修改或重新保存；同步仍独立运行。" : "快捷键由后台注册，关闭主窗口仍有效。";
            if (HistoryCreated) await HistoryContents.RefreshFrom(snapshot);
        }
        catch { if (CanRefresh) { StateText.Text = "后台正在启动或处理操作"; InboxMetadata(null, "暂时无法读取收件项"); } }
        finally { if (CanRefresh) SetBusy(busy); }
    }
    private static string Time(long timestamp) => DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    private async Task<bool> Action(string method, object? parameters = null)
    {
        if (busy) return false; SetBusy(true);
        var success = false;
        try { var result = await agent.Call(method, parameters); success = true; if (!closed) { Show("操作完成", result.TryGetProperty("outcome", out var outcome) ? outcome.GetString() switch { "filtered" => "内容已被敏感策略或过滤规则阻止。", "current" or "skipped" => "没有需要应用的新内容；不会重放已接收的剪贴板。", "stored" => "已存入敏感收件区，未写入系统剪贴板。", _ => "同步操作已完成。" } : "设置或本地操作已完成。", InfoBarSeverity.Success); } }
        catch (Exception error) { Error(error); }
        finally
        {
            // Commands can persist a new configuration even when reporting its
            // direction fails. Refresh the revision before enabling navigation.
            try { await Refresh(); }
            finally { SetBusy(false); }
        }
        return success;
    }
    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (config is null) { Navigation.SelectedItem = SettingsNav; return; }
        if (!running) { try { AgentClient.Start(); await Task.Delay(500); await Refresh(); } catch (Exception error) { Error(error); } return; }
        await Action("setPaused", new { paused = !paused });
    }
    private async void Push_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (state is "conflict" or "expired" && !await Confirm("发送本机内容？", "这会明确选择当前系统剪贴板，替换服务端的最新内容。其他设备可能接收到它。", "发送本机内容")) return;
        await Action("pushNow");
    }
    private async void Pull_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (state is "conflict" or "expired" && !await Confirm("接收远端内容？", "这会放弃尚未发送的本机内容，并接收尚未消费的远端最新消息。", "接收远端内容")) return;
        await Action("pullNow");
    }
    private async void Direction_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updating || busy || config is null || !running) return;
        var updated = config.Copy(); updated.Direction = (DirectionBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "both";
        await Action("updateSettings", new { config = updated, expectedRevision = revision });
    }
    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return; SetBusy(true);
        try { if (!await agent.Stop()) throw new IOException(); Show("后台已退出", "配对身份与同步状态已保留。关闭自启开关可避免下次登录时再次启动。", InfoBarSeverity.Success); }
        catch (Exception error) { Error(error); }
        finally { SetBusy(false); await Refresh(); }
    }
    private static bool SameServer(string a, string b) => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y) && x.AbsoluteUri.TrimEnd('/') == y.AbsoluteUri.TrimEnd('/');
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return; SetBusy(true);
        try
        {
            var server = ServerBox.Text.Trim(); var user = UserBox.Text;
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || string.IsNullOrWhiteSpace(user)) { Show("检查连接信息", "请填写 HTTPS 服务端根地址和有效账户。", InfoBarSeverity.Warning); return; }
            if (config is not null && SameServer(server, config.Server) && user == config.User && PasswordBox.Password.Length == 0) { AgentClient.Start(); await Task.Delay(500); await Refresh(); Navigation.SelectedItem = HomeNav; return; }
            if (PasswordBox.Password.Length == 0) { Show("需要密码", "首次连接或更改账户时，请输入账户密码。", InfoBarSeverity.Warning); return; }
            var reset = File.Exists(ConfigPath);
            if (reset && !await Confirm("重新配对此设备？", "这会放弃尚未发送的内容和当前敏感收件项，并重新建立设备身份。旧服务端设备记录可在服务端管理页面删除。", "重新配对")) return;
            if (!await agent.Stop()) { Show("后台仍在退出", "请稍后重试，或从托盘退出后台。", InfoBarSeverity.Warning); return; }
            var start = new ProcessStartInfo(AgentClient.AgentPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "pair", server, user, "--password-stdin" }) start.ArgumentList.Add(argument);
            if (reset) start.ArgumentList.Add("--reset");
            using var process = Process.Start(start) ?? throw new IOException();
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(PasswordBox.Password); process.StandardInput.Close(); PasswordBox.Password = "";
            await process.WaitForExitAsync(); await output; var code = (await error).Trim();
            if (process.ExitCode != 0) {
                var message = code.Contains("protocol_unsupported", StringComparison.Ordinal) ? "协议版本不匹配，请同时升级服务端与客户端。" :
                    code.Contains("revocation_unconfirmed", StringComparison.Ordinal) ? "旧会话撤销未确认，原配对已保留。请先由旧服务端管理员撤销令牌；迁移方法见 README。" :
                    code.Contains("credentials", StringComparison.Ordinal) ? "账户或密码不正确。" : "请检查服务端地址、网络、证书、设备状态和本地权限。";
                Show("连接未完成", message, InfoBarSeverity.Error); return;
            }
            ReadConfig(); formLoaded = false; AgentClient.Start(); await Task.Delay(500); await Refresh(); Navigation.SelectedItem = HomeNav;
            Show("配对完成", "设备身份已保存，日常同步无需再次输入账户密码。", InfoBarSeverity.Success);
        }
        catch (Exception error) { Error(error); }
        finally { PasswordBox.Password = ""; SetBusy(false); }
    }
    private FilterSettings FilterDraft() => new() { Mode = (FilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "off", Patterns = PatternsBox.Text.Split('\n').Select(s => s.TrimEnd('\r')).Where(s => s.Length > 0).ToArray(), Downloads = FilterDownloads.IsOn };
    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (busy || config is null) return;
        if (!double.IsFinite(IntervalBox.Value) || !double.IsFinite(HistoryLimitBox.Value) || !double.IsFinite(HistoryDaysBox.Value)) { Show("检查数值", "间隔、历史条数与天数必须填写有效整数。", InfoBarSeverity.Warning); return; }
        if (IntervalBox.Value != Math.Truncate(IntervalBox.Value) || HistoryLimitBox.Value != Math.Truncate(HistoryLimitBox.Value) || HistoryDaysBox.Value != Math.Truncate(HistoryDaysBox.Value)) { Show("检查数值", "请填写整数。", InfoBarSeverity.Warning); return; }
        var updated = config.Copy(); updated.AllowSensitive = SensitiveToggle.IsOn; updated.AutoApplySensitive = AutoSensitiveToggle.IsOn; updated.IntervalSec = (int)IntervalBox.Value; updated.Filter = FilterDraft(); updated.History = new() { Enabled = HistoryToggle.IsOn, Limit = (int)HistoryLimitBox.Value, Days = (int)HistoryDaysBox.Value };
        if (await Action("updateSettings", new { config = updated, expectedRevision = formRevision })) LoadForm();
    }
    private async void ReloadSettings_Click(object sender, RoutedEventArgs e) { if (busy) return; await Refresh(); LoadForm(); ReadStartup(); }
    private void SensitiveToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (AutoSensitiveToggle is not null) AutoSensitiveToggle.IsEnabled = SensitiveToggle.IsOn;
    }
    private void OpenPrivacySettings_Click(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedItem = SettingsNav; PrivacySettingsSection.IsExpanded = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
            if (closed || !ReferenceEquals(Navigation.SelectedItem, SettingsNav)) return;
            PageScroll.UpdateLayout();
            // Bring the actual toggle into view, not the expander's header.
            // Expansion and the page's scroll extent update in separate passes.
            AutoSensitiveToggle.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
        });
    }
    private void OpenInboxWindow_Click(object sender, RoutedEventArgs e)
    {
        if (!running) return;
        HideInbox();
        try { ((App)Application.Current).OpenInbox(false, true); }
        catch (Exception error) { Show("无法打开敏感收件小窗", $"窗口错误代码：0x{error.HResult:X8}。", InfoBarSeverity.Error); }
    }

    private async void TestFilter_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try { var result = await agent.Call("testFilter", new { filter = FilterDraft(), text = FilterTestText.Text }); FilterTestResult.Text = $"规则{(result.GetProperty("matched").GetBoolean() ? "匹配" : "未匹配")}；发送：{(result.GetProperty("uploadAllowed").GetBoolean() ? "允许" : "阻止")}，接收：{(result.GetProperty("downloadAllowed").GetBoolean() ? "允许" : "阻止")}"; }
        catch (Exception error) { Error(error); }
    }
    private void ApplyAppearance()
    {
        Root.RequestedTheme = appearance.RequestedTheme;
        Navigation.FontSize = appearance.FontSize; Root.Resources["ControlContentThemeFontSize"] = (double)appearance.FontSize;
        ApplyCaptionTheme();
        ((App)Application.Current).ApplyPopupAppearance(appearance);
    }
    private void ApplyCaptionTheme()
    {
        if (closed) return;
        var dark = Root.ActualTheme == ElementTheme.Dark ? 1 : 0;
        DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(window), 20, ref dark, sizeof(int));
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    private void Appearance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updating) return;
        try
        {
            appearance.Theme = (ThemeChoice.SelectedItem as ComboBoxItem)?.Tag as string ?? "system";
            appearance.FontSize = int.Parse((FontChoice.SelectedItem as ComboBoxItem)?.Tag as string ?? "14", CultureInfo.InvariantCulture);
            appearance.TrayAcrylic = TrayMaterialChoice.SelectedIndex == 1;
            appearance.Save();
            ApplyAppearance();
        }
        catch { Show("无法保存外观", "请检查本地数据目录权限。", InfoBarSeverity.Error); }
    }
    private void ReadStartup()
    {
        if (!SettingsCreated) return;
        updating = true;
        try { StartupToggle.IsOn = StartupSettings.Enabled(); StartupState.Text = StartupToggle.IsOn ? "已创建当前用户的登录启动项。" : "当前未启用登录启动。"; }
        catch { StartupState.Text = "启动项无法读取或被其他目标占用，未修改现有文件。"; }
        finally { updating = false; }
    }
    private void Startup_Toggled(object sender, RoutedEventArgs e)
    {
        if (!initialized || updating) return;
        try { StartupSettings.Set(StartupToggle.IsOn); ReadStartup(); Show("自启设置已更新", "此设置作用于当前 Windows 用户，下次登录时生效。", InfoBarSeverity.Success); }
        catch { Show("自启设置未完成", "启动项可能被其他目标占用，或系统限制了写入权限。现有启动项未被覆盖。", InfoBarSeverity.Error); ReadStartup(); }
    }
    private async void WindowsStartup_Click(object sender, RoutedEventArgs e) { try { await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:startupapps")); } catch { Show("无法打开系统设置", "可从 Windows 设置 → 应用 → 启动查看。", InfoBarSeverity.Warning); } }
    private void History_Expanding(Expander sender, ExpanderExpandingEventArgs args) { EnsurePage("history"); HistoryContents.SetActive(CanRefresh); }
    private void History_Collapsed(Expander sender, ExpanderCollapsedEventArgs args) { if (HistoryCreated) HistoryContents.SetActive(false); }
    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (busy || !await Confirm("清空本地历史？", "将删除普通历史与收藏，不改变同步身份、游标、敏感收件项或系统剪贴板。", "清空历史")) return;
        await Action("clearHistory"); if (HistoryCreated) await HistoryContents.Refresh();
    }
    private ulong shortcutRevision;
    private void LoadShortcuts()
    {
        HistoryShortcutBox.Text = ShortcutText.Format(config?.Shortcuts.History);
        InboxShortcutBox.Text = ShortcutText.Format(config?.Shortcuts.Inbox);
        shortcutRevision = revision;
    }
    private async void SaveShortcuts_Click(object sender, RoutedEventArgs e)
    {
        if (busy || !running || config is null) return;
        try
        {
            var updated = config.Copy();
            updated.Shortcuts = new() { History = ShortcutText.Parse(HistoryShortcutBox.Text), Inbox = ShortcutText.Parse(InboxShortcutBox.Text) };
            if (updated.Shortcuts.History is not null && updated.Shortcuts.History == updated.Shortcuts.Inbox) throw new FormatException();
            if (await Action("updateSettings", new { config = updated, expectedRevision = shortcutRevision, rebindShortcuts = true })) LoadShortcuts();
        }
        catch (FormatException) { Show("快捷键格式无效", "请输入如 Ctrl+Alt+H 的组合；两个功能不能使用同一组合。", InfoBarSeverity.Warning); }
    }
    private async void ReloadShortcuts_Click(object sender, RoutedEventArgs e) { if (!busy) { await Refresh(); LoadShortcuts(); } }
    private async void CopyInbox_Click(object sender, RoutedEventArgs e)
    {
        var id = inboxId;
        if (busy || id is null || !await Confirm("复制敏感文本？", "此操作会将敏感文本写入系统剪贴板，其他应用可以读取。会附带敏感标记，请求排除 Windows 剪贴板历史和云同步。", "复制")) return;
        await Action("copyInbox", new { id });
    }
    private async void ClearInbox_Click(object sender, RoutedEventArgs e) { if (!busy && inboxId is not null) { var id = inboxId; HideInbox(); await Action("clearInbox", new { id }); } }
    private void HideInbox()
    {
        inboxGeneration++; inboxRevealed = false;
        InboxText.Text = inboxId is null ? "暂无敏感收件项" : "••••••••";
        InboxText.IsTextSelectionEnabled = false; RevealInboxButton.Content = "显示";
        InboxPreviewNote.Visibility = Visibility.Collapsed;
    }
    private void InboxControls()
    {
        CopyInboxButton.IsEnabled = RevealInboxButton.IsEnabled = DeleteInboxButton.IsEnabled = !busy && running && inboxId is not null;
        OpenInboxButton.IsEnabled = !busy && running;
    }
    private void InboxMetadata(JsonElement? inbox, string? unavailable = null)
    {
        var id = inbox.HasValue && inbox.Value.ValueKind == JsonValueKind.Object ? inbox.Value.GetProperty("id").GetString() : null;
        if (id != inboxId || unavailable is not null) { inboxId = id; HideInbox(); }
        InboxText.Text = id is null ? unavailable ?? "暂无敏感收件项" : InboxText.Text;
        InboxTime.Text = id is null ? "收到时间：—" : $"收到时间：{Time(inbox!.Value.GetProperty("receivedAt").GetInt64())}";
        InboxControls();
    }
    private async void RevealInbox_Click(object sender, RoutedEventArgs e)
    {
        if (busy || inboxId is null) return;
        if (inboxRevealed) { HideInbox(); return; }
        var id = inboxId; var generation = ++inboxGeneration;
        SetBusy(true);
        try
        {
            var preview = await agent.ReadInboxPreview(id);
            if (closed || generation != inboxGeneration || id != inboxId) return;
            InboxText.Text = preview.Text; InboxText.IsTextSelectionEnabled = true;
            InboxPreviewNote.Visibility = preview.Truncated ? Visibility.Visible : Visibility.Collapsed;
            inboxRevealed = true; RevealInboxButton.Content = "隐藏";
        }
        catch (Exception error) { if (!closed) { HideInbox(); Error(error); } }
        finally { if (!closed) { SetBusy(false); await Refresh(); } }
    }
    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try { var data = await agent.Call("exportDiagnostics"); Directory.CreateDirectory(AgentClient.DataPath); var path = Path.Combine(AgentClient.DataPath, "diagnostics.json"); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })); DiagnosticsResult.Text = $"已保存到 {path}。文件不含正文、账户密码、设备令牌或过滤规则。"; }
        catch (Exception error) { Error(error); }
    }
}
public sealed class HistoryRow
{
    public string Id { get; set; } = ""; public string Preview { get; set; } = ""; public string Detail { get; set; } = ""; public bool Favorite { get; set; } public string FavoriteLabel => Favorite ? "取消收藏" : "收藏";
}
