using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Pult.Agent;

internal sealed class CodexAccount
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private string? executable;
    private CodexLimits? latest;

    public CodexLimits? Latest => Volatile.Read(ref latest);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var delay = RefreshInterval;
            using (var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                request.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    if (executable is null || !File.Exists(executable))
                        executable = await FindExecutableAsync(request.Token);
                    if (executable is not null)
                    {
                        var limits = await ReadAsync(executable, request.Token);
                        Volatile.Write(ref latest, limits);
                        if (limits?.FiveHour?.ResetsAt is { } fiveHour)
                            delay = DelayBeforeReset(delay, fiveHour);
                        if (limits?.Weekly?.ResetsAt is { } weekly)
                            delay = DelayBeforeReset(delay, weekly);
                    }
                }
                catch (Exception ex) when (ex is IOException or Win32Exception or JsonException or OperationCanceledException)
                {
                    // The tablet marks the last successful response stale and then hides it.
                    if (ex is Win32Exception) executable = null;
                }
            }
            if (cancellationToken.IsCancellationRequested) return;
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static TimeSpan DelayBeforeReset(TimeSpan delay, DateTimeOffset resetsAt)
    {
        var remaining = resetsAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return delay;
        var afterReset = remaining + TimeSpan.FromSeconds(2);
        return afterReset < delay ? afterReset : delay;
    }

    private static async Task<string?> FindExecutableAsync(CancellationToken cancellationToken)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = Path.Combine(directory.Trim('"'), "codex.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }

        // The desktop app can supply codex.exe even when the tray agent's startup PATH omits it.
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        using var process = Start(powershell, "-NoProfile", "-NonInteractive", "-Command",
            "(Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1).InstallLocation");
        try
        {
            var directory = (await process.StandardOutput.ReadToEndAsync(cancellationToken)).Trim();
            await process.WaitForExitAsync(cancellationToken);
            var path = Path.Combine(directory, "app", "resources", "codex.exe");
            return process.ExitCode == 0 && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
        }
        finally { Stop(process); }
    }

    private static async Task<CodexLimits?> ReadAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Start(executable, "app-server", "--listen", "stdio://");
        try
        {
            await SendAsync(process, JsonSerializer.Serialize(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "pult", version = AgentHost.Version } } }), cancellationToken);
            await ReceiveAsync(process, 1, cancellationToken);
            await SendAsync(process, """{"method":"initialized"}""", cancellationToken);
            await SendAsync(process, """{"id":2,"method":"account/rateLimits/read"}""", cancellationToken);
            var result = await ReceiveAsync(process, 2, cancellationToken);
            return CodexLimits.FromAccountResponse(result, DateTimeOffset.UtcNow);
        }
        finally { Stop(process); }
    }

    private static Process Start(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new IOException("Unable to start Codex.");
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task SendAsync(Process process, string message, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteLineAsync(message.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    private static async Task<JsonElement> ReceiveAsync(Process process, int id, CancellationToken cancellationToken)
    {
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("id", out var responseId) ||
                responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt32(out var number) || number != id)
                continue;
            if (message.TryGetProperty("result", out var result)) return result.Clone();
            throw new IOException("Codex App Server returned an error.");
        }
        throw new EndOfStreamException("Codex App Server closed the connection.");
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }
}
