using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace RustClipSync;

internal sealed class TrayMenuWindow : Window
{
    private const int ExtendedWindowStyle = -20;
    private const int LayeredWindow = 0x00080000;
    private const uint UseLayerAlpha = 0x00000002;

    private readonly Grid anchor = new();
    private readonly MenuFlyout flyout = new() { ShouldConstrainToRootBounds = false };
    private readonly AgentClient agent = new() { Scope = "tray" };
    private bool closed;

    internal bool IsExecuting { get; private set; }

    internal TrayMenuWindow(PointInt32 point, bool paused, AppearanceSettings appearance, Action openMain)
    {
        anchor.RequestedTheme = appearance.RequestedTheme;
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

        // Shell coordinates and the monitor work area are both in screen pixels.
        var area = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest).WorkArea;
        var x = Math.Clamp(point.X, area.X, area.X + area.Width - 1);
        var y = Math.Clamp(point.Y, area.Y, area.Y + area.Height - 1);
        AppWindow.MoveAndResize(new RectInt32(x, y, 1, 1));

        var acrylic = appearance.TrayAcrylic && DesktopAcrylicController.IsSupported();
        var style = acrylic ? "TrayMenuAcrylicStyle" : "TrayMenuSolidStyle";
        flyout.MenuFlyoutPresenterStyle = (Style)Application.Current.Resources[style];
        if (acrylic) flyout.SystemBackdrop = new DesktopAcrylicBackdrop();

        var open = Item("TrayOpen", "打开 RustClipSync", Symbol.OpenPane);
        open.Click += (_, _) => openMain();
        var pause = Item("TrayPause", paused ? "恢复同步" : "暂停同步", paused ? Symbol.Play : Symbol.Pause);
        pause.Click += async (_, _) => await ExecuteAsync(async () => { await agent.Call("setPaused", new { paused = !paused }); });
        var quit = Item("TrayQuit", "退出 RustClipSync", Symbol.Cancel);
        quit.Click += async (_, _) => await ExecuteAsync(async () =>
        {
            if (!await agent.Stop()) throw new IOException();
        });
        flyout.Items.Add(open);
        flyout.Items.Add(pause);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(quit);

        anchor.Loaded += ShowMenu;
        // Click handlers must be able to finish their IPC even after the flyout dismisses.
        flyout.Closed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && !IsExecuting) Close();
        });
        Closed += (_, _) =>
        {
            closed = true;
            agent.Close();
        };
    }

    private void ShowMenu(object sender, RoutedEventArgs args)
    {
        anchor.Loaded -= ShowMenu;
        flyout.ShowAt(anchor, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Standard });
    }

    private static MenuFlyoutItem Item(string automationId, string label, Symbol symbol)
    {
        var item = new MenuFlyoutItem { Text = label, Icon = new SymbolIcon(symbol) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, automationId);
        return item;
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        if (IsExecuting || closed) return;
        IsExecuting = true;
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
            if (!closed) Close();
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
}
