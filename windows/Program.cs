using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Skydive.Windows;

internal sealed class Hud : Window
{
    private static readonly Dictionary<string, Action> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["open notepad"] = () => Open("notepad.exe"),
        ["open calculator"] = () => Open("ms-calculator:"),
        ["open file explorer"] = () => Open("explorer.exe"),
        ["open settings"] = () => Open("ms-settings:"),
        ["volume up"] = () => MediaKey(0xAF),
        ["volume down"] = () => MediaKey(0xAE),
        ["toggle mute"] = () => MediaKey(0xAD),
    };

    private readonly TextBox input = new() { Padding = new Thickness(8) };
    private readonly Button listen = new() { Content = "Listen", Padding = new Thickness(12, 6, 12, 6) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    private SpeechRecognitionEngine? recognizer;
    private bool listening;
    private bool heardCommand;

    [STAThread]
    private static void Main() => new Application().Run(new Hud());

    private Hud()
    {
        Title = "Skydive";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(19, 25, 36));
        Foreground = Brushes.White;

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Skydive", FontSize = 24, Margin = new Thickness(0, 0, 0, 12) });
        var controls = new DockPanel();
        var run = new Button { Content = "Run", IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
        foreach (var button in new[] { listen, run })
        {
            button.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(button, Dock.Right);
            controls.Children.Add(button);
        }

        AutomationProperties.SetName(input, "Desktop command");
        controls.Children.Add(input);
        panel.Children.Add(controls);
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", Commands.Keys),
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        });
        Content = panel;
        status.Text = "Type a command or select Listen.";
        Loaded += (_, _) => input.Focus();
        run.Click += (_, _) => Run(input.Text);
        listen.Click += (_, _) => ToggleListening();
        Closed += (_, _) =>
        {
            var engine = recognizer;
            recognizer = null;
            engine?.Dispose();
        };
    }

    private void ToggleListening()
    {
        if (listening)
        {
            recognizer?.RecognizeAsyncCancel();
            listen.IsEnabled = false;
            return;
        }

        try
        {
            recognizer ??= CreateRecognizer();
            heardCommand = false;
            recognizer.RecognizeAsync(RecognizeMode.Single);
            listening = true;
            listen.Content = "Stop";
            status.Text = "Listening for one command…";
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            status.Text = $"Voice input unavailable. {error.Message} You can still type commands.";
        }
    }

    private SpeechRecognitionEngine CreateRecognizer()
    {
        var english = SpeechRecognitionEngine.InstalledRecognizers()
            .FirstOrDefault(info => info.Culture.TwoLetterISOLanguageName == "en");
        if (english is null)
            throw new InvalidOperationException("Install a Windows English speech recognizer.");

        var engine = new SpeechRecognitionEngine(english.Id);
        try
        {
            var builder = new GrammarBuilder(new Choices(Commands.Keys.ToArray())) { Culture = english.Culture };
            engine.LoadGrammar(new Grammar(builder));
            engine.SetInputToDefaultAudioDevice();
            engine.InitialSilenceTimeout = TimeSpan.FromSeconds(5);
            engine.SpeechRecognized += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (recognizer != engine || args.Result.Confidence < 0.65)
                    return;

                heardCommand = true;
                input.Text = args.Result.Text;
                Run(input.Text);
            });
            engine.RecognizeCompleted += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                if (recognizer != engine)
                    return;

                listening = false;
                listen.IsEnabled = true;
                listen.Content = "Listen";
                if (args.Error is not null)
                    status.Text = $"Voice input stopped. {args.Error.Message}";
                else if (args.Cancelled)
                    status.Text = "Listening stopped.";
                else if (!heardCommand)
                    status.Text = "No supported command heard. Try again or type a command.";
            });
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    private void Run(string text)
    {
        var command = text.Trim();
        if (!Commands.TryGetValue(command, out var action))
        {
            status.Text = "Choose one of the commands listed below.";
            return;
        }

        try
        {
            action();
            status.Text = $"Sent: {command}";
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            status.Text = $"Could not run the command. {error.Message}";
        }
    }

    private static void Open(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private static void MediaKey(byte key)
    {
        const uint KeyUp = 2;
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, KeyUp, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
}
