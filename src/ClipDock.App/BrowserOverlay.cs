using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ClipDock.App;

// The save tab at the top center of Chrome and Edge. It is there for as long as the browser is in front, and on the
// browser behind ClipDock while ClipDock itself is, so that opening ClipDock shows it at once.
internal sealed class BrowserOverlay : IDisposable
{
    private readonly Action<BrowserAddressResult> receive;
    private readonly BrowserAddressReader reader = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly Window pill;
    private readonly Button button;
    private CancellationTokenSource? readCancellation;
    private nint browserWindow;
    private nint handle;
    private BrowserFrame browserFrame;
    private bool enabled, disposed, busy, open;
    private DateTime lastHover;

    internal BrowserOverlay(Action<BrowserAddressResult> receive)
    {
        this.receive = receive;
        button = new Button
        {
            BorderThickness = new Thickness(0), Padding = new Thickness(0), MinHeight = 0, Focusable = false,
            ToolTip = ClipDock.Core.Localization.Text("このページのURLをClipDockで確認する")
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(button, ClipDock.Core.Localization.Text("ClipDockに取り込む"));
        button.Click += Capture_Click;
        pill = new Window
        {
            Title = ClipDock.Core.Localization.Text("ClipDock 保存タブ"), FontFamily = UiFont.For(ClipDock.Core.Localization.Language), WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
            Focusable = false,
            Content = button
        };
        ShowLabel();
        pill.SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(pill).Handle;
            BrowserWindow.SetWindowLongPtr(handle, -20, BrowserWindow.GetWindowLongPtr(handle, -20) | 0x08000080);
            HwndSource.FromHwnd(handle)?.AddHook(WindowMessage);
        };
        timer.Tick += (_, _) => UpdatePosition();
    }

    internal bool Enabled
    {
        get => enabled;
        set
        {
            if (disposed || enabled == value) return;
            enabled = value;
            if (enabled) timer.Start();
            else { timer.Stop(); readCancellation?.Cancel(); Clear(); }
        }
    }

    private void Clear() { pill.Hide(); browserWindow = 0; }
    private void ShowLabel()
    {
        button.Content = open ? ClipDock.Core.Localization.Text("↓  ClipDockに取り込む") : "↓ ClipDock";
        button.FontSize = open ? 13 : 11;
    }

    private static nint WindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0021) { handled = true; return 3; }
        return 0;
    }

    private void UpdatePosition()
    {
        if (!enabled || disposed || busy) return;
        var target = BrowserWindow.GetForegroundWindow();
        var inFront = BrowserWindow.TryGet(target, out var browser);
        if (!inFront) target = BrowserWindow.IsOwn(target) ? BrowserWindow.FindBehind(target, out browser) : 0;
        if (target == 0 || !BrowserTabLayout.Fits(browser) || !BrowserWindow.GetCursorPos(out var cursor)) { Clear(); return; }
        // The tab leaves a browser that is being moved or resized, and is back where it comes to rest.
        var moved = browserWindow == target && browserFrame != browser;
        if (browserWindow != target) lastHover = DateTime.MinValue;
        browserWindow = target;
        browserFrame = browser;
        if (moved) { pill.Hide(); return; }

        if (BrowserTabLayout.Hovers(browser, open, cursor.X, cursor.Y)) lastHover = DateTime.UtcNow;
        var opening = DateTime.UtcNow - lastHover < TimeSpan.FromMilliseconds(450);
        if (open != opening) { open = opening; ShowLabel(); }
        var bounds = BrowserTabLayout.Place(browser, open);
        if (handle == 0) new WindowInteropHelper(pill).EnsureHandle();
        BrowserWindow.PlaceTab(handle, browserWindow, bounds, inFront);
        if (pill.IsVisible) return;
        pill.Show();
        BrowserWindow.PlaceTab(handle, browserWindow, bounds, inFront);
    }

    private async void Capture_Click(object sender, RoutedEventArgs e)
    {
        if (!enabled || disposed || busy || browserWindow == 0) return;
        var source = browserWindow;
        busy = true;
        pill.Hide();
        using var cancellation = readCancellation = new CancellationTokenSource();
        try
        {
            // The address is read from the browser in front only; behind ClipDock it has to come forward first.
            if (BrowserWindow.GetForegroundWindow() != source)
            {
                BrowserWindow.SetForegroundWindow(source);
                await Task.Delay(150);
            }
            var result = await reader.ReadAsync(source, cancellation.Token);
            if (enabled && !disposed && !cancellation.IsCancellationRequested) receive(result);
        }
        finally { readCancellation = null; busy = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        Enabled = false;
        disposed = true;
        pill.Close();
    }
}
