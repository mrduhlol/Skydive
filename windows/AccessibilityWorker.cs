using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Skydive.Windows;

internal static class AccessibilityWorker
{
    public static void Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var elements = new Dictionary<string, AutomationElement>();
        while (input.ReadLine() is { } line)
        {
            using var request = JsonDocument.Parse(line);
            var data = request.RootElement;
            var id = data.GetProperty("id").GetInt64();
            try
            {
                object result = data.GetProperty("cmd").GetString() == "snapshot"
                    ? Snapshot(data, id, elements)
                    : Act(data, id, elements);
                output.WriteLine(JsonSerializer.Serialize(result));
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                output.WriteLine(JsonSerializer.Serialize(new { id, ok = false, error = "Action failed" }));
            }
        }
    }

    private static object Snapshot(JsonElement request, long id, Dictionary<string, AutomationElement> elements)
    {
        elements.Clear();
        var rows = new List<object>();
        if (!request.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var processId))
            return new { id, ok = true, elements = rows };
        var condition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
        var limit = Math.Clamp(request.GetProperty("max_elements").GetInt32(), 1, 100);
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<AutomationElement>();
        foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, condition))
            queue.Enqueue(window);
        for (var visited = 0; queue.Count > 0 && rows.Count < limit && visited < 400; visited++)
        {
            var element = queue.Dequeue();
            try
            {
                var current = element.Current;
                var rect = current.BoundingRectangle;
                if (!current.IsOffscreen && !rect.IsEmpty && rect.Width > 0 && rect.Height > 0)
                {
                    var key = $"e{rows.Count + 1}";
                    var actions = new List<string>();
                    if (element.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                        actions.Add("click");
                    if (!current.IsPassword && element.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
                        && !((ValuePattern)value).Current.IsReadOnly)
                        actions.Add("fill");
                    var role = current.IsPassword ? "password" : current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    rows.Add(new
                    {
                        id = key, role, name = current.IsPassword ? "" : current.Name, value = "",
                        bounds = new[] { (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height },
                        focused = current.HasKeyboardFocus, actions,
                    });
                    elements[key] = element;
                }
                for (var child = walker.GetFirstChild(element); child is not null && queue.Count < 400; child = walker.GetNextSibling(child))
                    queue.Enqueue(child);
            }
            catch (ElementNotAvailableException) { }
        }
        return new { id, ok = true, elements = rows };
    }

    private static object Act(JsonElement request, long id, Dictionary<string, AutomationElement> elements)
    {
        var key = request.GetProperty("el_id").GetString() ?? "";
        if (!elements.TryGetValue(key, out var element))
            return new { id, ok = false, error = "Element unavailable" };
        var action = request.GetProperty("action").GetString();
        if (action is "click" or "press" or "invoke" && element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            ((InvokePattern)invoke).Invoke();
        else if (action == "fill" && !element.Current.IsPassword && element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
            ((ValuePattern)value).SetValue(request.GetProperty("text").GetString() ?? "");
        else
            return new { id, ok = false, error = "Unsupported action" };
        return new { id, ok = true, result = action };
    }
}
