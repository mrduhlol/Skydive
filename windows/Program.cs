using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Skydive.Windows;

internal sealed class Hud : Window
{
    private readonly StreamWriter output = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
    private readonly Button toggle = new();
    private readonly TextBlock status = new() { Foreground = Brushes.White, MaxWidth = 360, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar progress = new() { Height = 3, Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly StackPanel confirmation = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private readonly Rectangle[] bands = Enumerable.Range(0, 9).Select(_ => new Rectangle
    {
        Width = 2, Height = 3, RadiusX = 1, RadiusY = 1, Margin = new Thickness(1), Fill = Brushes.Silver,
    }).ToArray();
    private long captureId;
    private string confirmId = "";
    private string state = "idle";
    private bool closing;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--uia-worker"])
            AccessibilityWorker.Run();
        else
            new Application().Run(new Hud());
    }

    private Hud()
    {
        Title = "Skydive";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.AddHook(KeepDesktopFocus);
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/SkydiveMark.png")),
            Width = 26, Height = 26, Margin = new Thickness(0, 0, 7, 0),
        });
        var meter = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var band in bands)
            meter.Children.Add(band);
        row.Children.Add(meter);
        status.Margin = new Thickness(9, 0, 0, 0);
        status.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(status);

        var style = new ControlTemplate(typeof(Button));
        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        pill.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        style.VisualTree = pill;
        toggle.Template = style;
        toggle.Cursor = System.Windows.Input.Cursors.Hand;
        toggle.Content = row;
        toggle.Click += (_, _) => Send(state is "acting" or "thinking" ? "stop" : "toggle_handsfree");

        var menu = new ContextMenu();
        MenuItem AddMenu(string label, string command)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => Send(command);
            menu.Items.Add(item);
            return item;
        }
        AddMenu("Push to talk", "toggle_ptt");
        AddMenu("Stop current task", "stop");
        AddMenu("Quit Skydive", "quit");
        toggle.ContextMenu = menu;

        foreach (var (label, command) in new[] { ("Cancel", "reject"), ("Run", "confirm") })
        {
            var button = new Button { Content = label, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(3) };
            button.Click += (_, _) => Send(command, confirmId);
            confirmation.Children.Add(button);
        }

        var stack = new StackPanel();
        stack.Children.Add(toggle);
        stack.Children.Add(progress);
        stack.Children.Add(confirmation);
        Content = new Border
        {
            CornerRadius = new CornerRadius(22), Background = new SolidColorBrush(Color.FromRgb(13, 19, 29)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(63, 88, 113)), BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 12, 6), Child = stack,
        };
        status.Text = "Starting Skydive";
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 10;
        };
        Loaded += (_, _) => _ = Task.Run(ReadEvents);
        Closed += (_, _) =>
        {
            if (!closing)
                Send("quit");
            output.Dispose();
        };
    }

    private static IntPtr KeepDesktopFocus(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int MouseActivate = 0x0021;
        const int NoActivate = 3;
        if (message != MouseActivate)
            return IntPtr.Zero;

        handled = true;
        return new IntPtr(NoActivate);
    }

    private void Send(string command, string id = "")
    {
        try
        {
            output.WriteLine(JsonSerializer.Serialize(new { cmd = command, confirm_id = id }));
        }
        catch (IOException)
        {
            closing = true;
            Dispatcher.BeginInvoke(Close);
        }
    }

    private async Task ReadEvents()
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            while (await input.ReadLineAsync() is { } line)
            {
                using var message = JsonDocument.Parse(line);
                await Dispatcher.InvokeAsync(() => Apply(message.RootElement));
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                closing = true;
                Close();
            });
        }
    }

    private void Apply(JsonElement message)
    {
        string Text(string key) => message.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
        long Number(string key) => message.TryGetProperty(key, out var value) && value.TryGetInt64(out var number) ? number : 0;
        var id = Number("capture_id");
        if (Text("type") == "audio")
        {
            if (state == "listening" && id == captureId && message.TryGetProperty("bands", out var amplitudes))
            {
                for (var i = 0; i < bands.Length && i < amplitudes.GetArrayLength(); i++)
                    bands[i].Height = 3 + 18 * Math.Clamp(amplitudes[i].GetDouble(), 0, 1);
            }
            return;
        }

        state = Text("state");
        captureId = id;
        confirmId = Text("confirm_id");
        var armed = message.TryGetProperty("handsfree", out var handsfree) && handsfree.GetBoolean();
        var summary = Text("summary");
        var command = Text("command");
        status.Text = command.Length > 0 ? command : state switch
        {
            "idle" => armed ? "Listening" : "Click to listen",
            "listening" => "Listening",
            "thinking" => "Thinking…",
            _ => summary.Length > 0 ? summary : state,
        };
        status.Foreground = armed || state == "listening" ? Brushes.PaleGreen : Brushes.White;
        AutomationProperties.SetName(toggle, state is "thinking" or "acting" ? "Stop current task" : armed ? "Stop listening" : "Start listening");
        confirmation.Visibility = confirmId.Length > 0 && Text("kind") == "confirm" ? Visibility.Visible : Visibility.Collapsed;
        progress.Visibility = state == "acting" && confirmation.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        var amount = message.TryGetProperty("progress", out var value) ? value.GetDouble() : -1;
        progress.IsIndeterminate = amount < 0;
        progress.Value = Math.Clamp(amount, 0, 1);
        foreach (var band in bands)
            band.Height = 3;
    }
}
