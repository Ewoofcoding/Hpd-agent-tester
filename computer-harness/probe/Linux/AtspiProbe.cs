using System.Text.Json.Nodes;
using Hpd.ComputerHarness.Probe.Linux.Atspi;
using Hpd.ComputerHarness.Probe.Linux.SessionBus;
using Tmds.DBus.Protocol;

namespace Hpd.ComputerHarness.Probe.Linux;

/// <summary>
/// AT-SPI2 over D-Bus through the Tmds.DBus.Generator proxies built from
/// at-spi2-core's xml/*.xml. Records native role numbers and names, state bit
/// indices, implemented interfaces and the Accessible properties.
/// </summary>
internal sealed class AtspiProbe : IProbe
{
    private const string RegistryBusName = "org.a11y.atspi.Registry";
    private const string RootPath = "/org/a11y/atspi/accessible/root";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);

    public async Task<JsonObject> RunAsync(ProbeTarget target, ProbeOptions options, CancellationToken deadline)
    {
        var result = new JsonObject();

        // 1. Session bus -> accessibility bus address. Turn session accessibility on the
        //    way a screen reader does (HCU: IsEnabled, never ScreenReaderEnabled).
        using var session = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("no DBUS_SESSION_BUS_ADDRESS"));
        await session.ConnectAsync().AsTask().WaitAsync(CallTimeout, deadline);
        var status = new Status(session, "org.a11y.Bus", "/org/a11y/bus");
        try { await status.SetIsEnabledAsync(true).WaitAsync(CallTimeout, deadline); result["a11y_enabled_set"] = true; }
        catch (Exception ex) { result["a11y_enabled_set"] = $"{ex.GetType().Name}: {ex.Message}"; }
        var address = await new Bus(session, "org.a11y.Bus", "/org/a11y/bus").GetAddressAsync().WaitAsync(CallTimeout, deadline);
        result["a11y_bus"] = address.Split(',')[0];

        using var a11y = new DBusConnection(address);
        await a11y.ConnectAsync().AsTask().WaitAsync(CallTimeout, deadline);
        var daemon = new DBus(a11y, "org.freedesktop.DBus", "/org/freedesktop/DBus");

        // 2. Find the application: by pid (bus-name credentials) or by accessible name.
        (string Bus, ObjectPath Path)? app = null;
        var seen = new JsonArray();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(options.FindSeconds);
        while (app is null && DateTime.UtcNow < until && !deadline.IsCancellationRequested)
        {
            seen.Clear();
            var apps = await new Accessible(a11y, RegistryBusName, RootPath).GetChildrenAsync().WaitAsync(CallTimeout, deadline);
            foreach (var (bus, path) in apps)
            {
                string? name = null; uint? pid = null;
                try { name = await new Accessible(a11y, bus, path).GetNameAsync().WaitAsync(CallTimeout, deadline); } catch { }
                try { pid = await daemon.GetConnectionUnixProcessIDAsync(bus).WaitAsync(CallTimeout, deadline); } catch { }
                seen.Add(new JsonObject { ["bus"] = bus, ["name"] = name, ["pid"] = pid });
                if ((target.Pid is { } p && pid == (uint)p) ||
                    (target.AppName is { } n && string.Equals(name, n, StringComparison.OrdinalIgnoreCase)))
                {
                    app = (bus, path);
                }
            }
            if (app is null) await Task.Delay(500, deadline);
        }
        result["applications_seen"] = seen;
        if (app is null)
        {
            result["ok"] = false;
            result["error"] = "target application not found on the accessibility bus";
            result["node_count"] = 0;
            return result;
        }

        // 3. Walk every top-level child (windows) of the application, depth-first, bounded.
        var count = 0;
        var truncated = false;
        var windows = new JsonArray();
        var appNode = new Accessible(a11y, app.Value.Bus, app.Value.Path);
        var tops = await appNode.GetChildrenAsync().WaitAsync(CallTimeout, deadline);
        foreach (var (bus, path) in tops)
        {
            var nodes = new JsonArray();
            var stack = new Stack<(string Bus, ObjectPath Path, int Depth, string Ix)>();
            stack.Push((bus, path, 0, "0"));
            while (stack.Count > 0)
            {
                if (count >= options.MaxNodes || deadline.IsCancellationRequested) { truncated = true; break; }
                var (b, p, depth, ix) = stack.Pop();
                var facts = await ReadNodeAsync(a11y, b, p, depth, ix);
                nodes.Add(facts.Json);
                count++;
                var kids = facts.Json["children"]?.AsArray();
                facts.Json.Remove("children");
                if (kids is null || kids.Count == 0) continue;
                if (depth + 1 > options.MaxDepth) { facts.Set("subtree_truncated", true); truncated = true; continue; }
                for (var i = kids.Count - 1; i >= 0; i--)
                {
                    var k = kids[i]!.AsObject();
                    stack.Push((k["bus"]!.GetValue<string>(), new ObjectPath(k["path"]!.GetValue<string>()), depth + 1, $"{ix}.{i}"));
                }
            }
            windows.Add(new JsonObject { ["bus"] = bus, ["path"] = path.ToString(), ["nodes"] = nodes });
        }

        result["ok"] = true;
        result["node_count"] = count;
        result["truncated"] = truncated;
        result["windows"] = windows;
        return result;
    }

    private static async Task<NodeFacts> ReadNodeAsync(DBusConnection c, string bus, ObjectPath path, int depth, string ix)
    {
        var f = new NodeFacts();
        f.Set("depth", depth);
        f.Set("index_path", ix);
        f.Set("object_path", path.ToString());
        var acc = new Accessible(c, bus, path);
        await f.TryAsync("role", () => acc.GetRoleAsync(), CallTimeout);
        await f.TryAsync("role_name", () => acc.GetRoleNameAsync(), CallTimeout);
        await f.TryAsync("name", () => acc.GetNameAsync(), CallTimeout);
        await f.TryAsync("description", () => acc.GetDescriptionAsync(), CallTimeout);
        await f.TryAsync("accessible_id", () => acc.GetAccessibleIdAsync(), CallTimeout);
        await f.TryAsync("help_text", () => acc.GetHelpTextAsync(), CallTimeout);
        await f.TryAsync("child_count", () => acc.GetChildCountAsync(), CallTimeout);
        await f.TryAsync("interfaces", () => acc.GetInterfacesAsync(), CallTimeout,
            v => Json.Array(v.Select(i => i.StartsWith("org.a11y.atspi.", StringComparison.Ordinal) ? i["org.a11y.atspi.".Length..] : i)));
        // State is two 32-bit words; record the set bit indices (AtspiStateType numbers).
        await f.TryAsync("state_bits", () => acc.GetStateAsync(), CallTimeout, words =>
        {
            var bits = new List<int>();
            for (var w = 0; w < words.Length; w++)
                for (var b = 0; b < 32; b++)
                    if ((words[w] & (1u << b)) != 0) bits.Add(w * 32 + b);
            return Json.Array(bits);
        });
        var interfaces = f.Json["interfaces"]?.AsArray().Select(n => n!.GetValue<string>()).ToHashSet() ?? new HashSet<string>();
        if (interfaces.Contains("Component"))
        {
            // Screen coordinates (ATSPI_COORD_TYPE_SCREEN = 0).
            await f.TryAsync("extents", () => new Component(c, bus, path).GetExtentsAsync(0), CallTimeout,
                e => Json.Array(new[] { e.Item1, e.Item2, e.Item3, e.Item4 }));
        }
        var children = await f.TryAsync("children_refs", () => acc.GetChildrenAsync(), CallTimeout, _ => null);
        f.Json.Remove("children_refs");
        if (children is not null)
        {
            f.Set("children", new JsonArray(children.Select(ch => (JsonNode?)new JsonObject { ["bus"] = ch.Item1, ["path"] = ch.Item2.ToString() }).ToArray()));
        }
        return f;
    }
}
