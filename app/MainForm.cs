using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace WireViewViewer;

// Hosts the viewer page (embedded web files) in WebView2 and answers its requests.
public sealed class MainForm : Form
{
    const string Origin = "https://app.wireview/";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(13, 13, 13) };
    readonly DeviceService _device;
    readonly ConcurrentDictionary<string, string> _openTokens = new();
    readonly string? _startFile;

    public MainForm(string? startFile)
    {
        _startFile = startFile;
        Text = "WireView Log Viewer";
        BackColor = Color.FromArgb(13, 13, 13);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1500, 950);
        MinimumSize = new Size(800, 600);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* default icon */ }
        Controls.Add(_web);
        _device = new DeviceService(Emit);
        Load += async (_, _) => await InitAsync();
        Resize += (_, _) => { UpdateTopStrip(); Emit("window.state", new { maximized = IsZoomed(Handle) }); };
        FormClosed += (_, _) => _device.Dispose();
    }

    async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebView);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("This app needs the Microsoft Edge WebView2 Runtime. Install it from Microsoft and start the app again.", Text);
            Close();
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        // the page header acts as the title bar (CSS app-region: drag): move, double-click to maximize, system menu
        core.Settings.IsNonClientRegionSupportEnabled = true;
        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnResource;
        core.WebMessageReceived += (_, e) => _ = HandleAsync(e.TryGetWebMessageAsString());
        core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
        core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(Origin)) { e.Cancel = true; OpenExternal(e.Uri); } };
        core.Navigate(Origin + "index.html");
    }

    static void OpenExternal(string uri)
    {
        if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
    }

    // ---- window chrome: no title bar, the page header takes its place ----
    // The caption is removed from the non-client area but the window keeps its frame, so Windows still
    // gives it resizing, snapping, the shadow and rounded corners. A thin strip of the form stays
    // uncovered at the top (when not maximized) so the top edge can still be dragged to resize.
    const int WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084;
    const int HTCLIENT = 1, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    const int SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92, DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);

    // Maximized: fill the monitor's work area. An auto-hide taskbar needs a 2 px gap on its edge,
    // or Windows treats the window as full screen and the taskbar no longer slides in (as Chromium does).
    static RECT MaximizedClient(IntPtr hWnd)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromWindow(hWnd, 2 /*MONITOR_DEFAULTTONEAREST*/), ref mi);
        var r = mi.rcWork;
        bool AutoHide(uint edge)
        {
            var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), uEdge = edge, rc = mi.rcMonitor };
            return SHAppBarMessage(0x0B /*ABM_GETAUTOHIDEBAREX*/, ref abd) != IntPtr.Zero;
        }
        if (AutoHide(0)) r.Left += 2;
        if (AutoHide(1)) r.Top += 2;
        if (AutoHide(2)) r.Right -= 2;
        if (AutoHide(3)) r.Bottom -= 2;
        return r;
    }

    int FrameThickness()
    {
        var dpi = GetDpiForWindow(Handle);
        return GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
    }

    int TopStrip() => IsZoomed(Handle) ? 0 : Math.Max(3, FrameThickness() / 2);

    void UpdateTopStrip()
    {
        var top = TopStrip();
        if (Padding.Top != top) Padding = new Padding(0, top, 0, 0);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1; // dark window border to match the page
        DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
        UpdateTopStrip();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCCALCSIZE && m.WParam != 0)
        {
            // let Windows size the frame, then give the caption's height back to the client area
            var top = Marshal.PtrToStructure<RECT>(m.LParam).Top;
            base.WndProc(ref m);
            var r = Marshal.PtrToStructure<RECT>(m.LParam);
            if (IsZoomed(Handle)) r = MaximizedClient(Handle);
            else r.Top = top;
            Marshal.StructureToPtr(r, m.LParam, false);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WM_NCHITTEST && m.Result == HTCLIENT && !IsZoomed(Handle))
        {
            var lp = m.LParam.ToInt64();
            var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            if (pt.Y < TopStrip())
            {
                var corner = FrameThickness() * 2;
                m.Result = pt.X < corner ? HTTOPLEFT : pt.X >= ClientSize.Width - corner ? HTTOPRIGHT : HTTOP;
            }
        }
    }

    // ---- local resources ----
    void OnResource(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath.TrimStart('/'));
        Stream? body = null;
        string type = "application/octet-stream";
        if (path.StartsWith("history/"))
        {
            var name = Path.GetFileName(path);
            var file = Path.Combine(AppPaths.History, name);
            if (name.EndsWith(".wvl", StringComparison.OrdinalIgnoreCase) && File.Exists(file)) body = File.OpenRead(file);
        }
        else if (path.StartsWith("open/") && _openTokens.TryGetValue(path[5..], out var real) && File.Exists(real))
        {
            body = File.OpenRead(real);
        }
        else
        {
            body = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + path);
            type = Path.GetExtension(path) switch { ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css", _ => type };
        }
        var env = _web.CoreWebView2.Environment;
        e.Response = body == null
            ? env.CreateWebResourceResponse(null, 404, "Not found", "")
            : env.CreateWebResourceResponse(body, 200, "OK", $"Content-Type: {type}\r\nCache-Control: no-store");
    }

    // ---- bridge ----
    void Emit(string evt, object? data)
    {
        var json = JsonSerializer.Serialize(new { @event = evt, data }, Json);
        if (IsDisposed) return;
        try { BeginInvoke(() => { if (_web.CoreWebView2 != null) _web.CoreWebView2.PostWebMessageAsJson(json); }); }
        catch (InvalidOperationException) { /* window closing */ }
    }

    async Task HandleAsync(string message)
    {
        var req = JsonNode.Parse(message)!;
        var id = req["id"]?.GetValue<int>() ?? 0;
        var method = req["method"]?.GetValue<string>() ?? "";
        var args = req["params"];
        object? result = null;
        string? error = null;
        try
        {
            result = await Task.Run(() => Dispatch(method, args));
        }
        catch (Exception ex) { error = ex.Message; }
        var json = JsonSerializer.Serialize(new { id, result, error }, Json);
        _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    object? Dispatch(string method, JsonNode? args)
    {
        switch (method)
        {
            case "app.info":
                string? startUrl = null, startName = null;
                if (_startFile != null && File.Exists(_startFile))
                {
                    var token = Guid.NewGuid().ToString("N");
                    _openTokens[token] = _startFile;
                    startUrl = Origin + "open/" + token;
                    startName = Path.GetFileName(_startFile);
                }
                return new { version = Application.ProductVersion, dataDir = AppPaths.Data, startUrl, startName };
            case "power.events":
                var (events, fresh, err) = PowerHistory.LoadAndUpdate();
                return new { events, fromWindows = fresh, error = err };
            case "device.ports":
                return WireViewDevice.FindPorts();
            case "device.connect":
                return _device.Connect(args?["port"]?.GetValue<string>());
            case "device.disconnect":
                _device.Disconnect();
                return true;
            case "device.clearFaults":
                return _device.ClearFaults();
            case "device.download":
                return _device.DownloadHistory(args?["full"]?.GetValue<bool>() ?? false);
            case "history.list":
                return new DirectoryInfo(AppPaths.History).GetFiles("*.wvl").OrderByDescending(f => f.Name)
                    .Select(f => new { name = f.Name, url = Origin + "history/" + f.Name, size = f.Length }).ToList();
            case "history.reveal":
                var target = args?["name"]?.GetValue<string>();
                var p = target != null ? Path.Combine(AppPaths.History, Path.GetFileName(target)) : AppPaths.History;
                System.Diagnostics.Process.Start("explorer.exe", File.Exists(p) ? $"/select,\"{p}\"" : $"\"{AppPaths.History}\"");
                return true;
            case "window.state":
                return Invoke(() => new { maximized = IsZoomed(Handle) });
            case "window.minimize":
                BeginInvoke(() => WindowState = FormWindowState.Minimized);
                return true;
            case "window.toggleMaximize":
                BeginInvoke(() => WindowState = IsZoomed(Handle) ? FormWindowState.Normal : FormWindowState.Maximized);
                return true;
            case "window.close":
                BeginInvoke(Close);
                return true;
            default:
                throw new InvalidOperationException("Unknown request " + method);
        }
    }
}
