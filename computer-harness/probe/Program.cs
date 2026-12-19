using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hpd.ComputerHarness.Probe;

// hpd-a11y-probe: launch (or find) one application, walk its accessibility tree
// through the native API, and write the raw native facts as JSON.
//
//   hpd-a11y-probe --launch <program> [--arg <a>]... [--app-name <name>]
//                  [--out dump.json] [--max-nodes 2000] [--max-depth 40]
//                  [--settle-seconds 3] [--timeout-seconds 60]
//
// It records what the OS says, not what the vocabulary concludes: native role,
// subrole, patterns or interfaces, state bits, attribute names. Every read that
// failed is recorded as an error on that node, never as an absent value.

var options = ProbeOptions.Parse(args);
var started = Stopwatch.StartNew();
var result = new JsonObject
{
    ["probe"] = "hpd-a11y-probe",
    ["os"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unknown",
    ["os_version"] = Environment.OSVersion.VersionString,
    ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
    ["target"] = new JsonObject { ["launch"] = options.Launch, ["app_name"] = options.AppName },
};

Process? launched = null;
int exitCode;
try
{
    if (options.Launch is not null)
    {
        var psi = new ProcessStartInfo(options.Launch) { UseShellExecute = false };
        foreach (var a in options.LaunchArgs) psi.ArgumentList.Add(a);
        launched = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {options.Launch}");
        result["target"]!["pid"] = launched.Id;
        await Task.Delay(TimeSpan.FromSeconds(options.SettleSeconds));
    }

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
    IProbe probe = OperatingSystem.IsWindows() ? new Hpd.ComputerHarness.Probe.Windows.UiaProbe()
                 : OperatingSystem.IsLinux() ? new Hpd.ComputerHarness.Probe.Linux.AtspiProbe()
                 : OperatingSystem.IsMacOS() ? new Hpd.ComputerHarness.Probe.MacOS.AxProbe()
                 : throw new PlatformNotSupportedException();

    var dump = await probe.RunAsync(new ProbeTarget(launched?.Id, options.AppName), options, deadline.Token);
    foreach (var (k, v) in dump) result[k] = v?.DeepClone();
    exitCode = dump["ok"]?.GetValue<bool>() == true ? 0 : 2;
}
catch (Exception ex)
{
    result["ok"] = false;
    result["fatal"] = $"{ex.GetType().Name}: {ex.Message}";
    exitCode = 1;
}
finally
{
    if (launched is { HasExited: false } && !options.KeepRunning)
    {
        try { launched.Kill(entireProcessTree: true); } catch { /* best effort */ }
    }
}

result["elapsed_ms"] = started.ElapsedMilliseconds;
var json = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
if (options.Out is not null) await File.WriteAllTextAsync(options.Out, json);
Console.WriteLine(options.Out is null ? json : $"wrote {options.Out}: ok={result["ok"]}, nodes={result["node_count"]}, {result["elapsed_ms"]} ms");
return exitCode;
