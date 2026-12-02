using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using WhyLag.Core;
using static WhyLag.Core.Localization.Loc;

namespace WhyLag.Collectors;

/// <summary>
/// The elevated side: runs the kernel latency trace and streams one JSON line per second through a named pipe that
/// only the starting user may open. It accepts no commands and exits when the WhyLag process that started it exits.
/// Started as <c>WhyLag.exe --latency-helper &lt;pipe&gt; &lt;user SID&gt; &lt;parent PID&gt;</c>.
/// </summary>
public static class LatencyHelperHost
{
    public const string Argument = "--latency-helper";

    public static int Run(string[] args)
    {
        if (args.Length < 4 || !int.TryParse(args[3], out var parentPid) || !IsValidPipeName(args[1])) return 2;
        var pipeName = args[1];
        SecurityIdentifier userSid;
        try
        {
            userSid = new SecurityIdentifier(args[2]);
        }
        catch (ArgumentException)
        {
            return 2;
        }
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 3;

        Process parent;
        try
        {
            parent = Process.GetProcessById(parentPid);
        }
        catch (ArgumentException)
        {
            return 4;
        }

        // A helper that was killed leaves the kernel trace running; its marker tells us it was ours. The marker
        // lives under HKLM, which only administrators can change – a file in a folder that standard users can
        // write to could be redirected to another file by a link.
        if (ReadMarker() is { } oldPid && !IsRunning(oldPid))
            KernelLatencyTracer.StopKernelLogger();

        using var tracer = new KernelLatencyTracer();
        tracer.Start();
        WriteMarker(Environment.ProcessId);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            tracer.Dispose();
            WriteMarker(null);
        };

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));

        using var exit = new CancellationTokenSource();
        parent.EnableRaisingEvents = true;
        parent.Exited += (_, _) => exit.Cancel();
        if (parent.HasExited) return 0;

        // The helper serves exactly one WhyLag recorder. If nobody connects (or reconnects) in time, the recorder
        // was restarted or closed, so the helper ends and frees the kernel trace.
        var connectTimeout = TimeSpan.FromSeconds(60);
        var failures = 0;
        while (!exit.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                // FirstPipeInstance: if another process already created a pipe with this name, the helper stops
                // instead of sharing it.
                pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }
            using var owned = pipe;
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
                wait.CancelAfter(connectTimeout);
                pipe.WaitForConnectionAsync(wait.Token).GetAwaiter().GetResult();
                connectTimeout = TimeSpan.FromSeconds(10);
                failures = 0;
                using var writer = new StreamWriter(pipe) { AutoFlush = true };
                tracer.TakeSecond(); // discard what accumulated while nobody listened
                while (!exit.IsCancellationRequested && pipe.IsConnected)
                {
                    exit.Token.WaitHandle.WaitOne(1000);
                    writer.WriteLine(JsonSerializer.Serialize(tracer.TakeSecond(), Json.Compact));
                }
            }
            catch (OperationCanceledException)
            {
                break; // WhyLag exited or nobody connected in time
            }
            catch (IOException)
            {
                // The client went away; give it a short chance to reconnect.
                if (++failures > 5) break;
                exit.Token.WaitHandle.WaitOne(500);
            }
        }
        tracer.Dispose();
        WriteMarker(null);
        return 0;
    }

    private const string MarkerKey = @"SOFTWARE\WhyLag";
    private const string MarkerValue = "LatencyHelperPid";

    /// <summary>Pipe names are created by WhyLag as "WhyLag.Latency.&lt;guid&gt;".</summary>
    internal static bool IsValidPipeName(string name) =>
        name.StartsWith("WhyLag.Latency.", StringComparison.Ordinal) && name.Length == 47 && name[15..].All(Uri.IsHexDigit);

    private static int? ReadMarker()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MarkerKey);
            return key?.GetValue(MarkerValue) as int?;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static void WriteMarker(int? pid)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(MarkerKey);
            if (pid is { } value) key.SetValue(MarkerValue, value, RegistryValueKind.DWord);
            else key.DeleteValue(MarkerValue, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Only used to clean up after a crash.
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// The WhyLag side: optionally starts the elevated helper (Windows asks for administrator approval) and adds its
/// per-driver DPC/ISR measurements to each tick.
/// </summary>
public sealed class LatencyHelperSource : IMetricSource
{
    private readonly CancellationTokenSource _cts = new();
    private volatile LatencySecond? _latest;
    private volatile string? _error;
    private Process? _helper;

    public string Name => WhyLag.Core.Localization.Loc.T("source.latency");

    /// <summary>
    /// The running helper. Changing a setting restarts the recorder; the new source connects to the same helper, which
    /// waits a few seconds for that, instead of asking for administrator approval again.
    /// </summary>
    private static Process? s_helper;
    private static string? s_pipeName;
    private static readonly Lock s_helperLock = new();

    public void Start() => _ = Task.Run(() => RunAsync(_cts.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        string pipeName;
        lock (s_helperLock)
        {
            if (s_helper is { HasExited: false } running && s_pipeName is { } name)
            {
                (_helper, pipeName) = (running, name);
            }
            else
            {
                pipeName = $"WhyLag.Latency.{Guid.NewGuid():N}";
                try
                {
                    using var identity = WindowsIdentity.GetCurrent();
                    _helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        ArgumentList = { LatencyHelperHost.Argument, pipeName, identity.User!.Value, Environment.ProcessId.ToString() },
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden,
                    });
                }
                catch (Win32Exception)
                {
                    _error = T("err.helper.declined");
                    return;
                }
                (s_helper, s_pipeName) = (_helper, pipeName);
            }
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (!IsServedBy(pipe, _helper))
                {
                    // Another program created a pipe with this name first. Its numbers are not measurements.
                    _error = T("err.helper.stopped");
                    return;
                }
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    _latest = JsonSerializer.Deserialize<LatencySecond>(line, Json.Compact);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or JsonException)
            {
                if (_helper is { HasExited: true } h)
                {
                    _error = h.ExitCode switch
                    {
                        3 => T("err.kernel.admin"),
                        _ => T("err.helper.stopped"),
                    };
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>True when the other end of the pipe is the helper process WhyLag started (or that cannot be told).</summary>
    internal static bool IsServedBy(PipeStream pipe, Process? helper)
    {
        if (helper is null) return true;
        int expected;
        try
        {
            expected = helper.Id;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        return !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server == (uint)expected;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    public void Collect(Tick tick)
    {
        if (_error is { } error) throw new InvalidOperationException(error);
        if (_latest is not { } s || DateTimeOffset.Now - s.Timestamp > TimeSpan.FromSeconds(2.5)) return;
        tick.Set(MetricKeys.DpcMaxUs, s.DpcMaxUs);
        tick.Set(MetricKeys.IsrMaxUs, s.IsrMaxUs);
        tick.Drivers.AddRange(s.Drivers);
    }

    public void Dispose() => _cts.Cancel(); // the helper exits by itself when WhyLag exits
}
