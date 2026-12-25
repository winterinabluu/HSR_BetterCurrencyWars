using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace CurrencyWars.App;

public partial class DiagnosticsPage : UserControl
{
    private string? _root;
    private DiagnosticSession? _session;

    public DiagnosticsPage() => InitializeComponent();

    internal void Refresh(string root)
    {
        _root = root;
        string? previous = (Sessions.SelectedItem as DiagnosticFolder)?.Path;
        try
        {
            var folders = new List<DiagnosticFolder>();
            if (Directory.Exists(root))
            {
                folders.AddRange(new DirectoryInfo(root).EnumerateDirectories()
                    .Where(folder => File.Exists(Path.Combine(folder.FullName, "events.jsonl"))
                        || File.Exists(Path.Combine(folder.FullName, "result.json")))
                    .OrderByDescending(folder => folder.CreationTime)
                    .Select(folder => new DiagnosticFolder(folder.FullName,
                        $"{folder.CreationTime:MM-dd HH:mm:ss} · {folder.Name[..Math.Min(8, folder.Name.Length)]}")));
                if (File.Exists(Path.Combine(root, "screen.png")))
                {
                    folders.Add(new(root, "单次截图诊断"));
                }
            }
            Sessions.ItemsSource = folders;
            Sessions.SelectedItem = folders.FirstOrDefault(folder => folder.Path == previous) ?? folders.FirstOrDefault();
            if (folders.Count == 0)
            {
                SummaryText.Text = "暂无诊断会话。可先执行一次截图诊断或开局刷取。";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SummaryText.Text = $"无法读取诊断目录 · {error.Message}";
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_root is not null)
        {
            Refresh(_root);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        string? folder = (Sessions.SelectedItem as DiagnosticFolder)?.Path ?? _root;
        if (folder is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            SummaryText.Text = $"无法打开诊断目录 · {error.Message}";
        }
    }

    private void Session_Changed(object sender, SelectionChangedEventArgs e)
    {
        _session = null;
        Actions.ItemsSource = null;
        Frames.ItemsSource = null;
        if (Sessions.SelectedItem is not DiagnosticFolder folder)
        {
            return;
        }
        try
        {
            _session = new DiagnosticSession(folder.Path);
            SummaryText.Text = _session.Summary;
            Frames.ItemsSource = _session.Frames;
            Frames.SelectedItem = _session.Frames.Contains("timeout.png") ? "timeout.png" : _session.Frames.FirstOrDefault();
            Actions.ItemsSource = _session.Events;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SummaryText.Text = $"无法读取会话 · {error.Message}";
        }
    }

    private void Action_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Actions.SelectedItem is DiagnosticEvent { Frame: { } frame } && Frames.Items.Contains(frame))
        {
            Frames.SelectedItem = frame;
        }
    }

    private void Frame_Changed(object sender, SelectionChangedEventArgs e)
    {
        PreviewImage.Source = null;
        FrameSurface.Visibility = Visibility.Collapsed;
        Overlay.Children.Clear();
        FrameInfo.Text = "暂无截图";
        if (Sessions.SelectedItem is not DiagnosticFolder folder || Frames.SelectedItem is not string filename)
        {
            return;
        }
        try
        {
            using var stream = new FileStream(Path.Combine(folder.Path, filename), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            FrameSurface.Width = bitmap.PixelWidth;
            FrameSurface.Height = bitmap.PixelHeight;
            PreviewImage.Source = bitmap;
            PreviewImage.Stretch = Stretch.Fill;
            FrameSurface.Visibility = Visibility.Visible;
            FrameInfo.Text = $"{bitmap.PixelWidth} × {bitmap.PixelHeight}";
            if (_session?.Overlays.TryGetValue(filename, out var metadata) == true)
            {
                DrawOverlay(metadata);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FileFormatException or NotSupportedException)
        {
            FrameInfo.Text = $"无法读取截图 · {error.Message}";
        }
    }

    private void DrawOverlay(DiagnosticOverlay metadata)
    {
        var labels = new List<string>();
        foreach (var region in metadata.Regions)
        {
            if (region.Right <= region.Left || region.Bottom <= region.Top)
            {
                continue;
            }
            var box = new Rectangle
            {
                Width = region.Right - region.Left, Height = region.Bottom - region.Top,
                Stroke = (Brush)FindResource("Accent"), StrokeThickness = 4
            };
            Canvas.SetLeft(box, region.Left);
            Canvas.SetTop(box, region.Top);
            Overlay.Children.Add(box);
            labels.Add(region.Label);
        }
        if (labels.Count > 0)
        {
            FrameInfo.Text += $" · 识别区域：{string.Join("、", labels.Distinct())}";
        }
        if (metadata.Point is [int x, int y])
        {
            var marker = new Ellipse { Width = 24, Height = 24, Stroke = Brushes.Gold, StrokeThickness = 5 };
            Canvas.SetLeft(marker, x - 12);
            Canvas.SetTop(marker, y - 12);
            Overlay.Children.Add(marker);
            FrameInfo.Text += " · 金色圆环为动作点";
        }
    }
}
