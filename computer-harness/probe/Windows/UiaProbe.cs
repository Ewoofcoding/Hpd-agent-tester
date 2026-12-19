using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace Hpd.ComputerHarness.Probe.Windows;

/// <summary>
/// Windows UI Automation through the CsWin32-generated COM interfaces.
/// Records control type, every UIA property the vocabulary reads, and the full
/// set of pattern-availability flags. A property the provider does not support
/// is recorded under "absent", distinct from a read that failed ("errors").
/// </summary>
internal sealed class UiaProbe : IProbe
{
    // Properties recorded for every node (names are UIA_*PropertyId without prefix/suffix).
    private static readonly string[] RecordedProperties =
    {
        "LocalizedControlType", "FrameworkId", "ClassName", "AutomationId", "IsEnabled", "IsOffscreen",
        "HasKeyboardFocus", "IsKeyboardFocusable", "IsPassword", "IsRequiredForForm", "IsDataValidForForm",
        "IsDialog", "HeadingLevel", "HelpText", "FullDescription", "BoundingRectangle",
        "ToggleToggleState", "ExpandCollapseExpandCollapseState", "SelectionItemIsSelected",
        "SelectionCanSelectMultiple", "ValueIsReadOnly", "WindowIsModal", "RangeValueValue",
        "LegacyIAccessibleRole", "LegacyIAccessibleState", "GridRowCount", "GridColumnCount",
    };

    public Task<JsonObject> RunAsync(ProbeTarget target, ProbeOptions options, CancellationToken deadline)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) throw new PlatformNotSupportedException();
        // COM calls run on one dedicated MTA thread (agent-desktop: CoIncrementMTAUsage / MTA).
        var tcs = new TaskCompletionSource<JsonObject>();
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(Run(target, options, deadline)); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static JsonObject Run(ProbeTarget target, ProbeOptions options, CancellationToken deadline)
    {
        var result = new JsonObject();
        var automation = (IUIAutomation2)new CUIAutomation8();
        // agent-desktop A31-1/A31-2: pattern calls steal focus unless AutoSetFocus is off.
        automation.AutoSetFocus = false;
        // Hung providers otherwise block for 30 s+.
        automation.ConnectionTimeout = 2000;
        automation.TransactionTimeout = 2000;
        result["uia"] = new JsonObject { ["auto_set_focus"] = false, ["connection_timeout_ms"] = 2000, ["transaction_timeout_ms"] = 2000 };
        var notSupported = automation.ReservedNotSupportedValue;

        var propertyIds = Enum.GetValues<UIA_PROPERTY_ID>()
            .ToDictionary(id => id.ToString().Replace("UIA_", "").Replace("PropertyId", ""), id => id);
        var patternFlags = propertyIds
            .Where(kv => kv.Key.StartsWith("Is", StringComparison.Ordinal) && kv.Key.EndsWith("PatternAvailable", StringComparison.Ordinal))
            .Select(kv => (Pattern: kv.Key[2..^"PatternAvailable".Length], Id: kv.Value))
            .ToArray();
        var recorded = RecordedProperties.Where(propertyIds.ContainsKey).Select(n => (Name: n, Id: propertyIds[n])).ToArray();
        var missingIds = RecordedProperties.Where(n => !propertyIds.ContainsKey(n)).ToArray();
        if (missingIds.Length > 0) result["unknown_property_names"] = Json.Array(missingIds);

        var walker = automation.ControlViewWalker;
        var root = automation.GetRootElement();

        // Find top-level windows of the target process (by pid, else by name).
        var windows = new List<IUIAutomationElement>();
        var seen = new JsonArray();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(options.FindSeconds);
        while (windows.Count == 0 && DateTime.UtcNow < until && !deadline.IsCancellationRequested)
        {
            seen.Clear();
            for (var w = walker.GetFirstChildElement(root); w is not null; w = walker.GetNextSiblingElement(w))
            {
                int pid = -1; string? name = null;
                try { pid = w.CurrentProcessId; } catch { }
                try { name = Str(w.CurrentName); } catch { }
                seen.Add(new JsonObject { ["pid"] = pid, ["name"] = name });
                var byPid = target.Pid is { } p && pid == p;
                var byName = target.AppName is { } n && name is not null && name.Contains(n, StringComparison.OrdinalIgnoreCase);
                if (byPid || byName) windows.Add(w);
            }
            if (windows.Count == 0) Thread.Sleep(500);
        }
        result["top_level_seen"] = seen;
        if (windows.Count == 0)
        {
            result["ok"] = false;
            result["error"] = "no top-level window of the target found";
            result["node_count"] = 0;
            return result;
        }

        var count = 0;
        var truncated = false;
        var outWindows = new JsonArray();
        foreach (var window in windows)
        {
            var nodes = new JsonArray();
            var stack = new Stack<(IUIAutomationElement El, int Depth, string Ix)>();
            stack.Push((window, 0, "0"));
            while (stack.Count > 0)
            {
                if (count >= options.MaxNodes || deadline.IsCancellationRequested) { truncated = true; break; }
                var (el, depth, ix) = stack.Pop();
                var f = ReadNode(el, depth, ix, recorded, patternFlags, notSupported);
                nodes.Add(f.Json);
                count++;
                var kids = new List<IUIAutomationElement>();
                try
                {
                    for (var c = walker.GetFirstChildElement(el); c is not null; c = walker.GetNextSiblingElement(c)) kids.Add(c);
                }
                catch (Exception ex) { f.Error("children", ex); }
                f.Set("child_count", kids.Count);
                if (kids.Count == 0) continue;
                if (depth + 1 > options.MaxDepth) { f.Set("subtree_truncated", true); truncated = true; continue; }
                for (var i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], depth + 1, $"{ix}.{i}"));
            }
            outWindows.Add(new JsonObject { ["nodes"] = nodes });
        }

        result["ok"] = true;
        result["node_count"] = count;
        result["truncated"] = truncated;
        result["windows"] = outWindows;
        return result;
    }

    private static NodeFacts ReadNode(IUIAutomationElement el, int depth, string ix,
        (string Name, UIA_PROPERTY_ID Id)[] recorded, (string Pattern, UIA_PROPERTY_ID Id)[] patternFlags, object notSupported)
    {
        var f = new NodeFacts();
        f.Set("depth", depth);
        f.Set("index_path", ix);
        f.Try("control_type", () => el.CurrentControlType.ToString().Replace("UIA_", "").Replace("ControlTypeId", ""));
        f.Try("name", () => Str(el.CurrentName));

        var absent = new List<string>();
        var props = new JsonObject();
        var isPassword = false;
        foreach (var (name, id) in recorded)
        {
            try
            {
                var v = el.GetCurrentPropertyValue(id);
                if (v is null || ReferenceEquals(v, notSupported)) { absent.Add(name); continue; }
                if (name == "IsPassword" && v is bool b) isPassword = b;
                props[name] = ToJson(v);
            }
            catch (Exception ex) { f.Error(name, ex); }
        }
        f.Set("properties", props);
        if (absent.Count > 0) f.Set("absent", Json.Array(absent));

        var patterns = new List<string>();
        foreach (var (pattern, id) in patternFlags)
        {
            try { if (el.GetCurrentPropertyValue(id) is true) patterns.Add(pattern); }
            catch (Exception ex) { f.Error($"Is{pattern}PatternAvailable", ex); }
        }
        f.Set("patterns", Json.Array(patterns));
        // Secure fields: never read the value (vocabulary rule `secure`).
        if (!isPassword && patterns.Contains("Value"))
        {
            f.Try("value_length", () => (Str(el.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId) is string s ? s : null) ?? "").Length);
        }
        return f;
    }

    private static JsonNode? ToJson(object v) => v switch
    {
        bool b => b,
        int i => i,
        double d => double.IsNaN(d) ? null : d,
        string s => s,
        double[] arr => Json.Array(arr),
        int[] arr => Json.Array(arr),
        _ => v.ToString(),
    };

    private static string? Str(BSTR b)
    {
        try { return b.ToString(); }
        finally { unsafe { if (b.Value is not null) Marshal.FreeBSTR((nint)b.Value); } }
    }

    private static string? Str(object? o) => o as string;
}
