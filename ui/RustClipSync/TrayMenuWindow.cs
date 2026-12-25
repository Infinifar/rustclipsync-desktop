using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.System;

namespace RustClipSync;

internal sealed class TrayMenuWindow : Window
{
    private const int ImmersiveDarkMode = 20;
    private const int WindowCornerPreference = 33;
    private const int RoundCorners = 2;
    private const string HomeGlyph = "\uE80F", PlayGlyph = "\uE768", PauseGlyph = "\uE769", CloseGlyph = "\uE711";
    private const uint SettingChangeMessage = 0x001A;
    private const uint DestroyWindowMessage = 0x0082;
    private const string AgentProperty = "RustClipSync.TrayMenu.Agent";
    private static readonly uint OpenMessage = RegisterWindowMessage("RustClipSync.TrayMenu.Open");

    private readonly IntPtr hwnd;
    private readonly MenuFlyoutPresenter menu = new()
    {
        Language = "zh-CN",
        MinWidth = 136,
        IsDefaultShadowEnabled = false,
        CornerRadius = new CornerRadius(0),
        Padding = new Thickness(0, 3, 0, 3),
        BorderThickness = new Thickness(1)
    };
    private readonly AgentClient agent = new() { Scope = "tray" };
    private readonly MenuFlyoutItem open, pause, quit;
    private readonly WindowSubclass subclass;
    private Process? owner;
    private Windows.Foundation.Size menuSize;
    private bool showing, paused, executing;
    private bool closed;

    internal TrayMenuWindow(AppearanceSettings appearance, Action openMain)
    {
        subclass = ReceiveMessage;
        Title = "RustClipSync 托盘菜单";
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        presenter.PreferredMinimumWidth = 1;
        presenter.PreferredMinimumHeight = 1;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        // DWM clips the whole window, including its backdrop, to the same outline.
        SetWindowAttribute(WindowCornerPreference, RoundCorners);
        open = Item("TrayOpen", "打开主窗口", HomeGlyph);
        open.Click += (_, _) => { Dismiss(); openMain(); };
        pause = Item("TrayPause", "暂停同步", PauseGlyph);
        pause.Click += async (_, _) => await ExecuteAsync(TogglePauseAsync);
        quit = Item("TrayQuit", "退出程序", CloseGlyph);
        quit.Click += async (_, _) => await ExecuteAsync(async () =>
        {
            if (!await agent.Stop()) throw new IOException();
        });
        // Keep the native menu items attached to a single presenter. ShowAt/Hide
        // would detach the items and recreate the popup surface on every click.
        var items = new MenuFlyout().Items;
        items.Add(open);
        items.Add(pause);
        items.Add(new MenuFlyoutSeparator { Padding = new Thickness(10, 2, 10, 2), MinHeight = 5 });
        items.Add(quit);
        menu.ItemsSource = items;
        Content = menu;
        menu.ActualThemeChanged += (_, _) => ApplyWindowTheme();
        ApplyAppearance(appearance);
        ApplySystemFont();

        menu.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape) return;
            args.Handled = true;
            Dismiss();
        };
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Dismiss();
        };
        Closed += (_, _) =>
        {
            closed = true;
            agent.Close();
        };
    }

    internal static Process? FindAgent(IntPtr agentWindow)
    {
        GetWindowThreadProcessId(agentWindow, out var processId);
        return processId == 0 ? null : AgentClient.Find(processId);
    }

    internal void Attach(IntPtr agentWindow, Process process)
    {
        if (owner?.Id == process.Id)
        {
            process.Dispose();
            return;
        }
        if (OpenMessage == 0 || !SetWindowSubclass(hwnd, subclass, 1, 0) ||
            !SetProp(hwnd, AgentProperty, agentWindow))
        {
            RemoveWindowSubclass(hwnd, subclass, 1);
            process.Dispose();
            if (!showing) Close();
            return;
        }
        owner = process;
        _ = CloseWhenAgentExits(process);
    }

    private async Task CloseWhenAgentExits(Process process)
    {
        try { await process.WaitForExitAsync(); }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
        if (!closed && ReferenceEquals(owner, process)) Close();
    }

    private IntPtr ReceiveMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == OpenMessage)
        {
            var packed = wParam.ToUInt64();
            var point = new PointInt32(unchecked((int)packed), unchecked((int)lParam.ToInt64()));
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High,
                () => Open(point, (packed >> 32) != 0));
            return IntPtr.Zero;
        }
        if (message == DestroyWindowMessage)
        {
            RemoveProp(hwnd, AgentProperty);
            RemoveWindowSubclass(hwnd, subclass, id);
        }
        if (message == SettingChangeMessage)
            DispatcherQueue.TryEnqueue(ApplySystemFont);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    internal void Open(PointInt32 point, bool isPaused)
    {
        if (closed || showing) return;
        SetPaused(isPaused);
        PlaceMenu(point);
        showing = true;
        Activate();
        if (GetForegroundWindow() != hwnd) SetForegroundWindow(hwnd);
        open.Focus(FocusState.Pointer);
    }

    private void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        pause.Text = paused ? "恢复同步" : "暂停同步";
        ((FontIcon)pause.Icon).Glyph = paused ? PlayGlyph : PauseGlyph;
    }

    private void PlaceMenu(PointInt32 point)
    {
        // XAML measures in DIPs. Both the shell point and work area use physical
        // screen coordinates, including negative positions on secondary monitors.
        var display = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        if (display.DisplayId.Value != DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).DisplayId.Value)
            AppWindow.Move(new PointInt32(area.X, area.Y));
        var scale = GetDpiForWindow(hwnd) / 96.0;
        var gap = (int)Math.Round(4 * scale);
        var width = Math.Min(area.Width, (int)Math.Ceiling(menuSize.Width * scale));
        var height = Math.Min(area.Height, (int)Math.Ceiling(menuSize.Height * scale));
        var x = Math.Clamp(point.X - width / 2, area.X, area.X + area.Width - width);
        var y = point.Y - gap - height;
        if (y < area.Y) y = point.Y + gap;
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Y + area.Height - height - gap));
        var bounds = new RectInt32(x, y, width, height);
        if (AppWindow.Position.X != x || AppWindow.Position.Y != y ||
            AppWindow.Size.Width != width || AppWindow.Size.Height != height)
            AppWindow.MoveAndResize(bounds);
    }

    internal void ApplyAppearance(AppearanceSettings appearance)
    {
        menu.RequestedTheme = appearance.RequestedTheme;
        var acrylic = appearance.TrayAcrylic && DesktopAcrylicController.IsSupported();
        var style = acrylic ? "TrayMenuAcrylicStyle" : "TrayMenuSolidStyle";
        menu.Style = (Style)Application.Current.Resources[style];
        if (acrylic != (SystemBackdrop is not null))
            SystemBackdrop = acrylic ? new DesktopAcrylicBackdrop() : null;
        ApplyWindowTheme();
    }

    private void ApplyWindowTheme() => SetWindowAttribute(ImmersiveDarkMode, menu.ActualTheme == ElementTheme.Dark ? 1 : 0);

    private void ApplySystemFont()
    {
        if (closed) return;
        var (family, size) = WindowsMenuFont.Read();
        var font = new FontFamily($"{family}, Microsoft YaHei UI");
        foreach (var item in new[] { open, pause, quit })
        {
            item.FontFamily = font;
            item.FontSize = size;
        }
        MeasureMenu();
    }

    private void MeasureMenu()
    {
        // The presenter's ScrollViewer can report a smaller viewport before
        // first activation. Measure the rows themselves, including the separator.
        var available = new Windows.Foundation.Size(float.PositiveInfinity, float.PositiveInfinity);
        menu.Measure(available);
        double width = 0, height = 0;
        foreach (FrameworkElement row in menu.Items)
        {
            row.Measure(available);
            width = Math.Max(width, row.DesiredSize.Width);
            height += row.DesiredSize.Height;
        }
        var border = menu.BorderThickness;
        var padding = menu.Padding;
        width += border.Left + border.Right + padding.Left + padding.Right;
        height += border.Top + border.Bottom + padding.Top + padding.Bottom;
        menuSize = new Windows.Foundation.Size(Math.Max(width, menu.MinWidth), height);
    }

    private void Dismiss()
    {
        if (closed || !showing) return;
        showing = false;
        AppWindow.Hide();
        if (owner is null && !executing)
            DispatcherQueue.TryEnqueue(() => { if (!closed && !showing && owner is null) Close(); });
    }

    private static MenuFlyoutItem Item(string automationId, string label, string glyph)
    {
        var item = new MenuFlyoutItem
        {
            Text = label,
            Icon = new FontIcon { Glyph = glyph, FontSize = 14, Width = 16, Height = 16, IsTextScaleFactorEnabled = false },
            CharacterSpacing = 30,
            Padding = new Thickness(10, 2, 12, 2),
            MinHeight = 26
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, automationId);
        return item;
    }

    private async Task TogglePauseAsync()
    {
        var target = !paused;
        try { await agent.Call("setPaused", new { paused = target }); }
        catch (AgentError error) when (error.Code == "direction_unconfirmed")
        {
            // The agent has already saved the local pause state and will retry reporting it.
        }
        if (!closed) SetPaused(target);
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        if (executing || closed) return;
        executing = true;
        Dismiss();
        pause.IsEnabled = quit.IsEnabled = false;
        try
        {
            await action();
        }
        catch
        {
            if (!closed) MessageBox(WinRT.Interop.WindowNative.GetWindowHandle(this),
                "无法完成操作。请打开 RustClipSync 检查后台状态。", "RustClipSync", 0x30);
        }
        finally
        {
            executing = false;
            if (!closed)
            {
                pause.IsEnabled = quit.IsEnabled = true;
                if (owner is null && !showing) Close();
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string title, uint type);

    private void SetWindowAttribute(int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    private delegate IntPtr WindowSubclass(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr window, WindowSubclass callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr window, WindowSubclass callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr window, string name);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
