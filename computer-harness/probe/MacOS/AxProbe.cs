using System.Text.Json.Nodes;

namespace Hpd.ComputerHarness.Probe.MacOS;

/// <summary>
/// macOS AX through hand-written HIServices P/Invoke. Records AXRole, AXSubrole,
/// the attribute and action names each element supports, and a fixed set of
/// state attributes. AXError codes are kept: AttributeUnsupported and NoValue are
/// "absent" answers, everything else is a failed read.
/// </summary>
internal sealed class AxProbe : IProbe
{
    private static readonly string[] StringAttributes = { "AXRole", "AXSubrole", "AXRoleDescription", "AXTitle", "AXDescription", "AXHelp", "AXIdentifier", "AXPlaceholderValue" };
    private static readonly string[] BoolAttributes = { "AXEnabled", "AXFocused", "AXSelected", "AXExpanded", "AXDisclosing", "AXHidden", "AXModal", "AXElementBusy", "AXRequired", "AXMinimized", "AXMain" };

    public Task<JsonObject> RunAsync(ProbeTarget target, ProbeOptions options, CancellationToken deadline)
    {
        var result = new JsonObject();
        var trusted = HIServices.AXIsProcessTrusted();
        result["ax_process_trusted"] = trusted;
        if (!trusted)
        {
            // Not a probe failure to hide: on hosted runners this is the TCC grant question.
            result["ok"] = false;
            result["error"] = "AXIsProcessTrusted() is false: this process has no Accessibility (TCC) grant";
            result["node_count"] = 0;
            return Task.FromResult(result);
        }
        if (target.Pid is not { } pid)
        {
            result["ok"] = false;
            result["error"] = "macOS probe needs --launch (target pid)";
            result["node_count"] = 0;
            return Task.FromResult(result);
        }

        var app = HIServices.AXUIElementCreateApplication(pid);
        HIServices.AXUIElementSetMessagingTimeout(app, 2.0f);

        // Wait for the application to publish windows.
        nint windowsArray = 0;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(options.FindSeconds);
        AXError err;
        do
        {
            err = HIServices.AXUIElementCopyAttributeValue(app, CF.Str("AXWindows"), out windowsArray);
            if (err == AXError.Success && windowsArray != 0 && CF.CFArrayGetCount(windowsArray) > 0) break;
            if (windowsArray != 0) { CF.CFRelease(windowsArray); windowsArray = 0; }
            Thread.Sleep(500);
        } while (DateTime.UtcNow < until && !deadline.IsCancellationRequested);
        if (windowsArray == 0)
        {
            result["ok"] = false;
            result["error"] = $"no AXWindows for pid {pid} (last AXError {err})";
            result["node_count"] = 0;
            return Task.FromResult(result);
        }

        var count = 0;
        var truncated = false;
        var outWindows = new JsonArray();
        var nWindows = CF.CFArrayGetCount(windowsArray);
        for (nint w = 0; w < nWindows; w++)
        {
            var nodes = new JsonArray();
            Walk(CF.CFArrayGetValueAtIndex(windowsArray, w), 0, "0", nodes, ref count, ref truncated, options, deadline);
            outWindows.Add(new JsonObject { ["nodes"] = nodes });
        }
        CF.CFRelease(windowsArray);
        CF.CFRelease(app);

        result["ok"] = true;
        result["node_count"] = count;
        result["truncated"] = truncated;
        result["windows"] = outWindows;
        return Task.FromResult(result);
    }

    private static void Walk(nint el, int depth, string ix, JsonArray nodes, ref int count, ref bool truncated, ProbeOptions options, CancellationToken deadline)
    {
        if (count >= options.MaxNodes || deadline.IsCancellationRequested) { truncated = true; return; }
        var f = ReadNode(el, depth, ix);
        nodes.Add(f.Json);
        count++;

        var e = HIServices.AXUIElementCopyAttributeValue(el, CF.Str("AXChildren"), out var children);
        if (e != AXError.Success) { if (!IsAbsent(e)) f.Error("AXChildren", e.ToString()); return; }
        try
        {
            var n = CF.CFArrayGetCount(children);
            f.Set("child_count", (long)n);
            if (n == 0) return;
            if (depth + 1 > options.MaxDepth) { f.Set("subtree_truncated", true); truncated = true; return; }
            // The array owns its elements; keep it alive while walking them.
            for (nint i = 0; i < n; i++) Walk(CF.CFArrayGetValueAtIndex(children, i), depth + 1, $"{ix}.{i}", nodes, ref count, ref truncated, options, deadline);
        }
        finally { CF.CFRelease(children); }
    }

    private static NodeFacts ReadNode(nint el, int depth, string ix)
    {
        var f = new NodeFacts();
        f.Set("depth", depth);
        f.Set("index_path", ix);
        var absent = new List<string>();

        foreach (var a in StringAttributes)
        {
            var e = HIServices.AXUIElementCopyAttributeValue(el, CF.Str(a), out var v);
            if (e == AXError.Success) { f.Set(a, CF.ToStr(v)); CF.CFRelease(v); }
            else if (IsAbsent(e)) absent.Add(a);
            else f.Error(a, e.ToString());
        }
        foreach (var a in BoolAttributes)
        {
            var e = HIServices.AXUIElementCopyAttributeValue(el, CF.Str(a), out var v);
            if (e == AXError.Success)
            {
                if (CF.CFGetTypeID(v) == CF.CFBooleanGetTypeID()) f.Set(a, CF.CFBooleanGetValue(v));
                else if (CF.ToDouble(v) is { } d) f.Set(a, d != 0);
                CF.CFRelease(v);
            }
            else if (IsAbsent(e)) absent.Add(a);
            else f.Error(a, e.ToString());
        }

        // AXValue: record only its kind and, for numbers, the value (toggle state). Never text: may be secure.
        var ev = HIServices.AXUIElementCopyAttributeValue(el, CF.Str("AXValue"), out var value);
        if (ev == AXError.Success)
        {
            var type = CF.CFGetTypeID(value);
            if (type == CF.CFNumberGetTypeID()) f.Set("AXValue_number", CF.ToDouble(value));
            else if (type == CF.CFStringGetTypeID()) f.Set("AXValue_kind", "string");
            else if (type == CF.CFBooleanGetTypeID()) f.Set("AXValue_number", CF.CFBooleanGetValue(value) ? 1 : 0);
            else f.Set("AXValue_kind", "other");
            CF.CFRelease(value);
        }
        else if (IsAbsent(ev)) absent.Add("AXValue");
        else f.Error("AXValue", ev.ToString());

        if (HIServices.AXUIElementIsAttributeSettable(el, CF.Str("AXValue"), out var settable) == AXError.Success)
            f.Set("AXValue_settable", settable);

        if (HIServices.AXUIElementCopyAttributeNames(el, out var names) == AXError.Success)
        { f.Set("attribute_names", Json.Array(CF.ToStringList(names))); CF.CFRelease(names); }
        if (HIServices.AXUIElementCopyActionNames(el, out var actions) == AXError.Success)
        { f.Set("action_names", Json.Array(CF.ToStringList(actions))); CF.CFRelease(actions); }

        if (absent.Count > 0) f.Set("absent", Json.Array(absent));
        return f;
    }

    private static bool IsAbsent(AXError e) => e is AXError.AttributeUnsupported or AXError.NoValue;
}
