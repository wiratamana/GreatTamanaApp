using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace GTA.App.Teams;

/// <summary>
/// Hosts a WebView2 (Edge engine) inside an Avalonia window.
/// Avalonia 11 has no web view of its own, so this makes a native child window (HWND), lets WebView2 draw into it,
/// and keeps the two the same size. Windows only (WebView2 runtime comes with Edge / Windows 11).
/// Audio, camera and microphone work like in Edge, because it IS Edge's engine.
/// </summary>
internal sealed class WebView2Host : NativeControlHost
{
    private IntPtr _hwnd;
    private CoreWebView2Controller? _controller;
    private bool _disposed;

    /// <summary>Raised on the UI thread when the web view is ready (<see cref="Web"/> is not null) or when it failed (error text).</summary>
    public event Action<string?>? WebInitialized;

    public CoreWebView2? Web => _controller?.CoreWebView2;

    /// <summary>Folder where cookies / sign-in of the web view are kept (so you stay signed in).</summary>
    public string UserDataFolder { get; set; } = "";

    /// <summary>Extra Chromium switches (memory tuning), added to the built-in ones.</summary>
    public string ExtraBrowserArguments { get; set; } = "";

    /// <summary>Called once, right after the web view exists and BEFORE the first navigation.</summary>
    public Action<CoreWebView2>? Configure { get; set; }

    #region Native child window

    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _hwnd = CreateWindowExW(0, "Static", "", WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 16, 16, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            GTA.Core.SessionFileLogger.Log($"[MEETING] CreateWindowEx failed: win32 error {err}, parent=0x{parent.Handle.ToInt64():X} ({parent.HandleDescriptor})");
            WebInitialized?.Invoke($"The native window for the meeting could not be created (Windows error {err}).");
            return base.CreateNativeControlCore(parent);
        }
        GTA.Core.SessionFileLogger.Log($"[MEETING] native child window 0x{_hwnd.ToInt64():X} created, parent=0x{parent.Handle.ToInt64():X} ({parent.HandleDescriptor})");

        _ = StartAsync();
        return new PlatformHandle(_hwnd, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        CloseController();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    #endregion

    #region WebView2

    private async Task StartAsync()
    {
        try
        {
            string folder = UserDataFolder;
            if (folder.Length > 0) Directory.CreateDirectory(folder);

            // Teams needs sound without a click ("autoplay") for the meeting audio. No GPU / feature tricks beyond that.
            string args = "--autoplay-policy=no-user-gesture-required";
            if (!string.IsNullOrWhiteSpace(ExtraBrowserArguments)) args += " " + ExtraBrowserArguments;
            GTA.Core.SessionFileLogger.Log("[MEETING] browser arguments: " + args);
            var options = new CoreWebView2EnvironmentOptions(args);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, folder.Length > 0 ? folder : null, options);
            if (_disposed) return;

            CoreWebView2Controller controller = await env.CreateCoreWebView2ControllerAsync(_hwnd);
            if (_disposed)
            {
                controller.Close();
                return;
            }

            _controller = controller;
            controller.IsVisible = true;
            ApplyBounds();
            Configure?.Invoke(controller.CoreWebView2);
            WebInitialized?.Invoke(null);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException)
        {
            WebInitialized?.Invoke("The Microsoft Edge WebView2 Runtime is not installed on this PC. Install it from Microsoft (\"WebView2 Runtime\"), then try again.");
        }
        catch (Exception ex)
        {
            WebInitialized?.Invoke("The meeting view could not start: " + ex.Message);
        }
    }

    /// <summary>Makes the web view as big as this control (in real pixels, not DIPs).</summary>
    private void ApplyBounds()
    {
        if (_controller == null) return;
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        int w = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
        int h = Math.Max(1, (int)Math.Round(Bounds.Height * scale));
        try
        {
            _controller.Bounds = new System.Drawing.Rectangle(0, 0, w, h);
            _controller.NotifyParentWindowPositionChanged();
        }
        catch
        {
            // controller already closed
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size s = base.ArrangeOverride(finalSize);
        ApplyBounds();
        return s;
    }

    private void CloseController()
    {
        _disposed = true;
        CoreWebView2Controller? c = _controller;
        _controller = null;
        if (c == null) return;
        try
        {
            c.CoreWebView2?.Navigate("about:blank"); // leaves the call cleanly
        }
        catch { /* ignore */ }
        try { c.Close(); } catch { /* ignore */ }
    }

    /// <summary>Stops the page (this also leaves the meeting). Safe to call more than once.</summary>
    public void Shutdown() => CloseController();

    #endregion
}
