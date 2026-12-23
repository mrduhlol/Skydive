using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Skydive.Windows;

internal sealed class Hud : Window
{
    private readonly Button toggle = new();
    private readonly TextBlock status = new() { Foreground = Brushes.White, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Ellipse indicator = new() { Width = 7, Height = 7, Margin = new Thickness(10, 0, 0, 0) };
    private readonly Rectangle[] bars = Enumerable.Range(0, 5).Select(_ => new Rectangle
    {
        Width = 2, Height = 3, RadiusX = 1, RadiusY = 1, Margin = new Thickness(1), Fill = Brushes.LightSkyBlue,
    }).ToArray();
    private readonly DesktopCommands commands = new();
    private SpeechRecognitionEngine? recognizer;
    private bool listening;

    [STAThread]
    private static void Main() => new Application().Run(new Hud());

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

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/SkydiveMark.png")),
            Width = 27, Height = 27, Margin = new Thickness(0, 0, 8, 0),
        });
        row.Children.Add(status);
        var meter = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
        };
        foreach (var bar in bars)
            meter.Children.Add(bar);
        row.Children.Add(meter);
        row.Children.Add(indicator);

        var style = new ControlTemplate(typeof(Button));
        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(13, 19, 29)));
        pill.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(63, 88, 113)));
        pill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(22));
        pill.SetValue(Border.PaddingProperty, new Thickness(12, 6, 12, 6));
        pill.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        style.VisualTree = pill;
        toggle.Template = style;
        toggle.Cursor = System.Windows.Input.Cursors.Hand;
        toggle.Content = row;
        toggle.Click += (_, _) => ToggleListening();
        var menu = new ContextMenu();
        var quit = new MenuItem { Header = "Quit Skydive" };
        quit.Click += (_, _) => Close();
        menu.Items.Add(quit);
        toggle.ContextMenu = menu;
        Content = toggle;
        SetListening(false, "Click to listen");
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 12;
        };
        Closed += (_, _) =>
        {
            var engine = recognizer;
            recognizer = null;
            engine?.Dispose();
        };
    }

    private void SetListening(bool active, string message)
    {
        listening = active;
        indicator.Fill = active ? Brushes.MediumSpringGreen : Brushes.SlateGray;
        AutomationProperties.SetName(toggle, active ? "Stop listening" : "Start listening");
        status.Text = message;
        if (!active)
            UpdateMeter(0);
    }

    private void ToggleListening()
    {
        try
        {
            if (listening)
            {
                SetListening(false, "Stopping…");
                toggle.IsEnabled = false;
                recognizer!.RecognizeAsyncCancel();
                return;
            }

            recognizer ??= CreateRecognizer();
            recognizer.RecognizeAsync(RecognizeMode.Multiple);
            SetListening(true, "Listening");
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            toggle.IsEnabled = true;
            SetListening(false, "Microphone unavailable");
            toggle.ToolTip = error.Message;
        }
    }

    private SpeechRecognitionEngine CreateRecognizer()
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        var current = System.Globalization.CultureInfo.CurrentUICulture;
        var language = installed.FirstOrDefault(info => info.Culture.Equals(current))
            ?? installed.FirstOrDefault(info => info.Culture.TwoLetterISOLanguageName == "en")
            ?? throw new InvalidOperationException("Install an English Windows desktop speech recognizer.");
        var engine = new SpeechRecognitionEngine(language.Id);
        try
        {
            engine.LoadGrammar(new DictationGrammar());
            engine.SetInputToDefaultAudioDevice();
            engine.AudioLevelUpdated += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (recognizer == engine && listening)
                    UpdateMeter(args.AudioLevel);
            });
            engine.SpeechRecognized += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (recognizer == engine && listening && args.Result.Confidence >= 0.55)
                    Execute(args.Result.Text);
            });
            engine.RecognizeCompleted += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (recognizer != engine)
                    return;
                toggle.IsEnabled = true;
                SetListening(false, args.Error is null ? "Click to listen" : "Listening stopped");
                toggle.ToolTip = args.Error?.Message;
            });
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    private void UpdateMeter(int level)
    {
        for (var i = 0; i < bars.Length; i++)
            bars[i].Height = 3 + Math.Min(14, level * (3 - Math.Abs(2 - i)) / 12.0);
    }

    private void Execute(string transcript)
    {
        try
        {
            status.Text = commands.Execute(transcript);
            toggle.ToolTip = transcript;
        }
        catch (Exception error) when (error is Win32Exception or COMException or IOException or UnauthorizedAccessException)
        {
            status.Text = "Windows couldn't run that";
            toggle.ToolTip = error.Message;
        }
    }
}

internal sealed class DesktopCommands
{
    private static readonly Regex LeadIn = new(@"^(?:(?:hey skydive|skydive|please|could you|can you|would you)\b[\s,]*)+", RegexOptions.IgnoreCase);
    private static readonly Regex OpenRequest = new(@"^(?:open|launch|start|bring up|pull up|run)(?: up)?\s+(.+)$", RegexOptions.IgnoreCase);
    private static readonly Regex WebRequest = new(@"^(?:search(?: the web)? for|look up|google|find online)\s+(.+)$", RegexOptions.IgnoreCase);
    private static readonly Regex Steps = new(@",?\s+(?:and\s+then|then)\s+", RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, string> BuiltIn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe", ["calculator"] = "ms-calculator:", ["calc"] = "ms-calculator:",
        ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe", ["settings"] = "ms-settings:",
        ["windows settings"] = "ms-settings:", ["task manager"] = "taskmgr.exe",
        ["browser"] = "https://www.google.com/", ["default browser"] = "https://www.google.com/",
        ["downloads"] = "shell:Downloads", ["documents"] = "shell:Personal",
    };

    public string Execute(string transcript)
    {
        var steps = Steps.Split(transcript);
        if (steps.Length > 5)
            return "Try five actions or fewer";

        var plan = new List<(string Label, Action Run)>();
        foreach (var step in steps)
        {
            var command = LeadIn.Replace(step.Trim(), "").TrimEnd('.', '?', '!', ',', ' ');
            command = Regex.Replace(command, @"\s+(?:for me|please)$", "", RegexOptions.IgnoreCase);
            var action = Resolve(command);
            if (action is null)
                return $"Couldn't act on “{command}”";
            plan.Add(action.Value);
        }

        foreach (var action in plan)
            action.Run();

        return plan.Count == 1 ? plan[0].Label : $"Sent {plan.Count} actions";
    }

    private static (string, Action)? Resolve(string command)
    {
        var lower = command.ToLowerInvariant();
        if (lower is "show desktop" or "show the desktop" or "go to the desktop")
            return ("Desktop", () => Shortcut(0x5B, 0x44));
        if ((lower.Contains("volume") || lower.Contains("sound")) && Regex.IsMatch(lower, @"\b(up|raise|increase|louder|down|lower|decrease|quieter)\b"))
        {
            var raise = Regex.IsMatch(lower, @"\b(up|raise|increase|louder)\b");
            return (raise ? "Volume up" : "Volume down", () => Key(raise ? (byte)0xAF : (byte)0xAE));
        }
        if (Regex.IsMatch(lower, @"^(?:toggle mute|mute(?: the)? (?:sound|volume|audio)|mute)$"))
            return ("Toggled mute", () => Key(0xAD));

        var search = WebRequest.Match(command);
        if (search.Success)
        {
            var query = search.Groups[1].Value;
            return ("Opened web search", () => Open("https://www.google.com/search?q=" + Uri.EscapeDataString(query)));
        }

        var launch = OpenRequest.Match(command);
        if (!launch.Success)
            return null;

        var name = Regex.Replace(launch.Groups[1].Value, @"^(?:the|my)\s+|\s+app$", "", RegexOptions.IgnoreCase);
        var target = BuiltIn.GetValueOrDefault(name) ?? FindInstalledApp(name);
        return target is null ? null : ($"Opening {name}", () => Open(target));
    }

    private static string? FindInstalledApp(string name)
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null)
            return null;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic? folder = shell.NameSpace("shell:AppsFolder");
        if (folder is null)
            return null;

        foreach (dynamic app in folder.Items())
        {
            string label = app.Name;
            if (string.Equals(label, name, StringComparison.OrdinalIgnoreCase))
                return @"shell:AppsFolder\" + (string)app.Path;
        }
        return null;
    }

    private static void Open(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private static void Key(byte key)
    {
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);
    }

    private static void Shortcut(byte modifier, byte key)
    {
        keybd_event(modifier, 0, 0, UIntPtr.Zero);
        Key(key);
        keybd_event(modifier, 0, 2, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
}

