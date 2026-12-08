using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace RustClipSync;

internal sealed class TrayMenuWindow : Window
{
    private const int ExtendedWindowStyle = -20;
    private const int LayeredWindow = 0x00080000;
    private const uint UseLayerAlpha = 0x00000002;
    private const uint SettingChangeMessage = 0x001A;
    private const uint DestroyWindowMessage = 0x0082;
    private const string AgentProperty = "RustClipSync.TrayMenu.Agent";
    private static readonly uint OpenMessage = RegisterWindowMessage("RustClipSync.TrayMenu.Open");

    private readonly Grid anchor = new();
    private readonly MenuFlyout flyout = new()
    {
        ShouldConstrainToRootBounds = false,
        AreOpenCloseAnimationsEnabled = false
    };
    private readonly AgentClient agent = new() { Scope = "tray" };
    private readonly MenuFlyoutItem open, pause, quit;
    private readonly FlyoutShowOptions showOptions = new() { ShowMode = FlyoutShowMode.Standard };
    private readonly WindowSubclass subclass;
    private Process? owner;
    private bool opening, paused, executing;
    private bool closed;

    internal TrayMenuWindow(AppearanceSettings appearance, Action openMain)
    {
        subclass = ReceiveMessage;
        Content = anchor;
        Title = "RustClipSync 托盘菜单";

        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        presenter.PreferredMinimumWidth = 1;
        presenter.PreferredMinimumHeight = 1;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        // The unbounded flyout paints in its own window. The anchor only supplies its position.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var extendedStyle = GetWindowLong(hwnd, ExtendedWindowStyle);
        SetWindowLong(hwnd, ExtendedWindowStyle, extendedStyle | LayeredWindow);
        SetLayeredWindowAttributes(hwnd, 0, 0, UseLayerAlpha);
        AppWindow.Resize(new SizeInt32(1, 1));

        open = Item("TrayOpen", "打开 RustClipSync", Symbol.OpenPane);
        open.Click += (_, _) => openMain();
        pause = Item("TrayPause", "暂停同步", Symbol.Pause);
        pause.Click += async (_, _) => await ExecuteAsync(TogglePauseAsync);
        quit = Item("TrayQuit", "退出 RustClipSync", Symbol.Cancel);
        quit.Click += async (_, _) => await ExecuteAsync(async () =>
        {
            if (!await agent.Stop()) throw new IOException();
        });
        flyout.Items.Add(open);
        flyout.Items.Add(pause);
        flyout.Items.Add(new MenuFlyoutSeparator { Padding = new Thickness(8, 2, 8, 2) });
        flyout.Items.Add(quit);
        ApplyAppearance(appearance);
        ApplySystemFont();

        anchor.Loaded += (_, _) =>
        {
            if (opening) ShowMenu();
            else if (owner is not null) AppWindow.Hide();
        };
        // Click handlers must be able to finish their IPC even after the flyout dismisses.
        flyout.Closed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && !opening && !flyout.IsOpen && !executing) Dismiss();
        });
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
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (OpenMessage == 0 || !SetWindowSubclass(hwnd, subclass, 1, 0) ||
            !SetProp(hwnd, AgentProperty, agentWindow))
        {
            RemoveWindowSubclass(hwnd, subclass, 1);
            process.Dispose();
            if (!opening && !AppWindow.IsVisible) Close();
            return;
        }
        owner = process;
        _ = CloseWhenAgentExits(process);
        if (!anchor.IsLoaded && !AppWindow.IsVisible) AppWindow.Show(false);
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
            DispatcherQueue.TryEnqueue(() => Open(point, (packed >> 32) != 0));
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
        if (closed || executing || opening || flyout.IsOpen) return;
        opening = true;
        if (paused != isPaused)
        {
            paused = isPaused;
            pause.Text = paused ? "恢复同步" : "暂停同步";
            ((SymbolIcon)pause.Icon).Symbol = paused ? Symbol.Play : Symbol.Pause;
        }

        // Shell coordinates and the monitor work area are both in screen pixels.
        var area = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest).WorkArea;
        var x = Math.Clamp(point.X, area.X, area.X + area.Width - 1);
        var y = Math.Clamp(point.Y, area.Y, area.Y + area.Height - 1);
        var position = AppWindow.Position;
        if (position.X != x || position.Y != y) AppWindow.Move(new PointInt32(x, y));

        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (opening && anchor.IsLoaded) ShowMenu();
    }

    internal void ApplyAppearance(AppearanceSettings appearance)
    {
        anchor.RequestedTheme = appearance.RequestedTheme;
        var acrylic = appearance.TrayAcrylic && DesktopAcrylicController.IsSupported();
        if (flyout.MenuFlyoutPresenterStyle is null || acrylic != (flyout.SystemBackdrop is not null))
        {
            var style = acrylic ? "TrayMenuAcrylicStyle" : "TrayMenuSolidStyle";
            flyout.MenuFlyoutPresenterStyle = (Style)Application.Current.Resources[style];
            flyout.SystemBackdrop = acrylic ? new DesktopAcrylicBackdrop() : null;
        }
    }

    private void ApplySystemFont()
    {
        if (closed) return;
        var (family, size) = WindowsMenuFont.Read();
        var font = new FontFamily(family);
        var compactSize = size > 11 ? Math.Max(11, size - 1) : size;
        foreach (var item in new[] { open, pause, quit })
        {
            if (item.FontFamily?.Source != family) item.FontFamily = font;
            item.FontSize = compactSize;
        }
    }

    private void ShowMenu()
    {
        opening = false;
        flyout.ShowAt(anchor, showOptions);
    }

    private void Dismiss()
    {
        if (owner is null) Close();
        else AppWindow.Hide();
    }

    private static MenuFlyoutItem Item(string automationId, string label, Symbol symbol)
    {
        var icon = new SymbolIcon(symbol)
        {
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform { ScaleX = 0.8125, ScaleY = 0.8125 }
        };
        var padding = new Thickness(8, 2, 8, 2);
        var item = new MenuFlyoutItem { Text = label, Icon = icon, MinHeight = 24, Padding = padding };
        item.Resources["MenuFlyoutItemThemePaddingNarrow"] = padding;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, automationId);
        return item;
    }

    private async Task TogglePauseAsync()
    {
        try { await agent.Call("setPaused", new { paused = !paused }); }
        catch (AgentError error) when (error.Code == "direction_unconfirmed")
        {
            // The agent has already saved the local pause state and will retry reporting it.
        }
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        if (executing || closed) return;
        executing = true;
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
            if (!closed && !flyout.IsOpen) Dismiss();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string title, uint type);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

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
