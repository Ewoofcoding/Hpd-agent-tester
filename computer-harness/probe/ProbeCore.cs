using System.Text.Json.Nodes;

namespace Hpd.ComputerHarness.Probe;

internal sealed record ProbeTarget(int? Pid, string? AppName);

internal interface IProbe
{
    /// <summary>
    /// Finds the target's windows and walks them. Returns at least
    /// <c>ok</c>, <c>node_count</c>, <c>truncated</c> and <c>windows</c> (each with a <c>nodes</c> array).
    /// </summary>
    Task<JsonObject> RunAsync(ProbeTarget target, ProbeOptions options, CancellationToken deadline);
}

internal sealed class ProbeOptions
{
    public string? Launch { get; private set; }
    public List<string> LaunchArgs { get; } = new();
    public string? AppName { get; private set; }
    public string? Out { get; private set; }
    public int MaxNodes { get; private set; } = 2000;
    public int MaxDepth { get; private set; } = 40;
    public double SettleSeconds { get; private set; } = 3;
    public double TimeoutSeconds { get; private set; } = 60;
    public double FindSeconds { get; private set; } = 20;
    public bool KeepRunning { get; private set; }

    public static ProbeOptions Parse(string[] args)
    {
        var o = new ProbeOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--launch": o.Launch = Next(); break;
                case "--arg": o.LaunchArgs.Add(Next()); break;
                case "--app-name": o.AppName = Next(); break;
                case "--out": o.Out = Next(); break;
                case "--max-nodes": o.MaxNodes = int.Parse(Next()); break;
                case "--max-depth": o.MaxDepth = int.Parse(Next()); break;
                case "--settle-seconds": o.SettleSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--timeout-seconds": o.TimeoutSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--find-seconds": o.FindSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--keep-running": o.KeepRunning = true; break;
                default: throw new ArgumentException($"unknown argument {args[i]}");
            }
        }
        if (o.Launch is null && o.AppName is null) throw new ArgumentException("give --launch and/or --app-name");
        return o;
    }
}

/// <summary>Collects one node's facts. A failed read is recorded under "errors", never as a missing value.</summary>
internal sealed class NodeFacts
{
    public JsonObject Json { get; } = new();
    private JsonObject? _errors;

    public void Set(string key, JsonNode? value) => Json[key] = value;

    public T? Try<T>(string key, Func<T> read, Func<T, JsonNode?>? toJson = null)
    {
        try
        {
            var v = read();
            Json[key] = toJson is null ? JsonValue.Create(v) : toJson(v);
            return v;
        }
        catch (Exception ex)
        {
            Error(key, ex);
            return default;
        }
    }

    public async Task<T?> TryAsync<T>(string key, Func<Task<T>> read, TimeSpan timeout, Func<T, JsonNode?>? toJson = null)
    {
        try
        {
            var v = await read().WaitAsync(timeout);
            Json[key] = toJson is null ? JsonValue.Create(v) : toJson(v);
            return v;
        }
        catch (Exception ex)
        {
            Error(key, ex);
            return default;
        }
    }

    public void Error(string key, Exception ex)
    {
        _errors ??= new JsonObject();
        Json["errors"] = _errors;
        _errors[key] = ex is TimeoutException ? "timeout" : $"{ex.GetType().Name}: {Trim(ex.Message)}";
    }

    public void Error(string key, string message)
    {
        _errors ??= new JsonObject();
        Json["errors"] = _errors;
        _errors[key] = message;
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}

internal static class Json
{
    public static JsonArray Array<T>(IEnumerable<T> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
}
