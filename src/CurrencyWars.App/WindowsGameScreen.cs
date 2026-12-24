using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using CurrencyWars.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using BitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;

namespace CurrencyWars.App;

internal sealed class WindowsGameScreen : IGameScreen, IDisposable
{
    private readonly IntPtr _window;
    private readonly OcrEngine _ocr;
    private Bitmap? _lastCapture;
    private ScreenText? _lastScreen;
    private bool _canClick;
    private Rectangle _lastBounds;
    private long _lastRead;
    private long? _lastClick;

    private WindowsGameScreen(IntPtr window, OcrEngine ocr)
    {
        _window = window;
        _ocr = ocr;
    }

    internal static OcrEngine CreateOcr() => OcrEngine.TryCreateFromLanguage(new Language("zh-Hans"))
        ?? OcrEngine.TryCreateFromLanguage(new Language("zh-CN"))
        ?? throw new InvalidOperationException("Windows 缺少简体中文 OCR。请安装简体中文语言的光学字符识别组件。");

    public static WindowsGameScreen Connect()
    {
        var ocr = CreateOcr();
        IntPtr foreground = Native.GetForegroundWindow();
        IntPtr window = IntPtr.Zero;
        foreach (var process in Process.GetProcessesByName("StarRail"))
        {
            using (process)
            {
                IntPtr handle = process.MainWindowHandle;
                if (handle != IntPtr.Zero && (window == IntPtr.Zero || handle == foreground))
                {
                    window = handle;
                }
            }
        }

        if (window == IntPtr.Zero)
        {
            throw new InvalidOperationException("没有找到《崩坏：星穹铁道》PC 客户端。打开游戏后再开始。");
        }

        if (Native.IsIconic(window))
        {
            Native.ShowWindowAsync(window, 9);
        }
        if (foreground != window)
        {
            Native.SetForegroundWindow(window);
        }

        return new WindowsGameScreen(window, ocr);
    }

    public async Task<ScreenText> ReadAsync(CancellationToken cancellationToken)
    {
        _canClick = false;
        if (_lastClick is long clicked)
        {
            TimeSpan remaining = TimeSpan.FromMilliseconds(700) - Stopwatch.GetElapsedTime(clicked);
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetActiveClient(out Rectangle bounds, out string reason))
        {
            return new ScreenText([], reason);
        }
        var capture = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(capture);
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        catch
        {
            capture.Dispose();
            throw;
        }

        _lastCapture?.Dispose();
        _lastCapture = capture;
        _lastScreen = null;
        long capturedAt = Stopwatch.GetTimestamp();
        var recognized = await RecognizeAsync(_ocr, capture, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetActiveClient(out var currentBounds, out reason) || currentBounds != bounds)
        {
            return new ScreenText([], reason.Length > 0 ? reason : "游戏窗口正在移动，等待重新定位。");
        }

        _lastBounds = bounds;
        _lastRead = capturedAt;
        _lastScreen = recognized;
        _canClick = true;
        return recognized;
    }

    internal static async Task<ScreenText> RecognizeAsync(OcrEngine ocr, Bitmap capture, CancellationToken token)
    {
        double scale = Math.Min(1.0, OcrEngine.MaxImageDimension / (double)Math.Max(capture.Width, capture.Height));
        using var resized = scale < 1.0
            ? new Bitmap(capture, Math.Max(1, (int)(capture.Width * scale)), Math.Max(1, (int)(capture.Height * scale)))
            : null;
        using var png = new MemoryStream();
        (resized ?? capture).Save(png, ImageFormat.Png);

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png.ToArray());
            await writer.StoreAsync().AsTask(token);
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        using var decoded = await decoder.GetSoftwareBitmapAsync().AsTask(token);
        using var bitmap = SoftwareBitmap.Convert(decoded, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var result = await ocr.RecognizeAsync(bitmap).AsTask(token);

        // Split OCR lines across large horizontal gaps so adjacent cards retain independent coordinates.
        var lines = new List<TextLine>();
        foreach (var line in result.Lines)
        {
            var words = line.Words.OrderBy(word => word.BoundingRect.X).ToArray();
            var group = new List<OcrWord>();
            foreach (var word in words)
            {
                if (group.Count > 0 && word.BoundingRect.X - group[^1].BoundingRect.Right
                    > Math.Max(bitmap.PixelWidth * 0.018, word.BoundingRect.Height * 1.8))
                {
                    lines.Add(ToLine(group, bitmap.PixelWidth, bitmap.PixelHeight));
                    group.Clear();
                }

                group.Add(word);
            }

            if (group.Count > 0)
            {
                lines.Add(ToLine(group, bitmap.PixelWidth, bitmap.PixelHeight));
            }
        }

        return new ScreenText(lines);
    }

    private static TextLine ToLine(List<OcrWord> words, int width, int height)
    {
        double x = (words.Min(word => word.BoundingRect.Left) + words.Max(word => word.BoundingRect.Right)) / 2;
        double y = (words.Min(word => word.BoundingRect.Top) + words.Max(word => word.BoundingRect.Bottom)) / 2;
        return new TextLine(string.Join(" ", words.Select(word => word.Text)), new Position(x / width, y / height));
    }

    public void Click(ScreenText observedScreen, Position position, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetActiveClient(out Rectangle bounds, out _))
        {
            throw new GameFrameChangedException();
        }
        if (!_canClick || !ReferenceEquals(observedScreen, _lastScreen) || bounds != _lastBounds
            || Stopwatch.GetElapsedTime(_lastRead) > TimeSpan.FromSeconds(4))
        {
            throw new GameFrameChangedException();
        }

        int x = bounds.Left + (int)(bounds.Width * position.X);
        int y = bounds.Top + (int)(bounds.Height * position.Y);
        var point = new Native.Point(x, y);
        if (!bounds.Contains(x, y) || Native.GetAncestor(Native.WindowFromPoint(point), 2) != _window)
        {
            throw new GameFrameChangedException();
        }

        if (!Native.SetCursorPos(x, y))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法移动鼠标。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetActiveClient(out var checkedBounds, out _) || checkedBounds != bounds
            || Native.GetAncestor(Native.WindowFromPoint(point), 2) != _window)
        {
            throw new GameFrameChangedException();
        }

        uint sent = Native.SendInput(2, [Native.Input.Mouse(0x0002), Native.Input.Mouse(0x0004)], Marshal.SizeOf<Native.Input>());
        if (sent != 2)
        {
            if (sent == 1)
            {
                Native.SendInput(1, [Native.Input.Mouse(0x0004)], Marshal.SizeOf<Native.Input>());
            }

            throw new InvalidOperationException("Windows 未能发送鼠标输入。若游戏以管理员身份运行，请让工具使用相同权限。");
        }

        _canClick = false;
        _lastClick = Stopwatch.GetTimestamp();
    }

    public void SaveDiagnostics(string directory)
    {
        if (_lastCapture is null)
        {
            return;
        }

        Directory.CreateDirectory(directory);
        _lastCapture.Save(Path.Combine(directory, "screen.png"), ImageFormat.Png);
        File.WriteAllLines(Path.Combine(directory, "ocr.txt"), _lastScreen?.Lines.Select(line =>
            FormattableString.Invariant($"[{line.Center.X:F3}, {line.Center.Y:F3}] {line.Text}")) ?? []);
    }

    private bool TryGetActiveClient(out Rectangle bounds, out string reason)
    {
        bounds = default;
        if (!Native.IsWindow(_window))
        {
            throw new InvalidOperationException("游戏窗口已关闭。");
        }

        if (Native.GetForegroundWindow() != _window || Native.IsIconic(_window))
        {
            reason = "已暂停 · 游戏回到前台后自动继续。";
            return false;
        }
        if (Native.GetAsyncKeyState(1) < 0)
        {
            reason = "已暂停 · 松开鼠标后重新定位。";
            return false;
        }

        var origin = new Native.Point();
        if (!Native.GetClientRect(_window, out var rect) || !Native.ClientToScreen(_window, ref origin)
            || rect.Right < 960 || rect.Bottom < 540)
        {
            reason = "已暂停 · 等待至少 960×540 的游戏画面。";
            return false;
        }

        var client = new Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom);
        if (!System.Windows.Forms.Screen.AllScreens.Any(screen => screen.Bounds.Contains(client)))
        {
            reason = "已暂停 · 等待游戏窗口完整移入一块屏幕。";
            return false;
        }

        double ratio = client.Width / (double)client.Height;
        bool is16By10 = Math.Abs(client.Height - client.Width * (10.0 / 16)) <= 1;
        if (Math.Abs(ratio - 16.0 / 9) > 0.055 && !is16By10)
        {
            reason = "已暂停 · 等待 16:9 或 16:10 游戏画面。";
            return false;
        }

        bounds = client;
        reason = "";
        return true;
    }

    public void Dispose() => _lastCapture?.Dispose();

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Point(int x, int y)
        {
            public int X = x;
            public int Y = y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Input
        {
            public uint Type;
            public MouseInput Data;

            public static Input Mouse(uint flags) => new() { Data = new MouseInput { Flags = flags } };
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MouseInput
        {
            public int X, Y;
            public uint MouseData, Flags, Time;
            public UIntPtr ExtraInfo;
        }

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr window, int id);
    }
}
