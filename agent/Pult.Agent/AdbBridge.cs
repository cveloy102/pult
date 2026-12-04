using System.Diagnostics;

namespace Pult.Agent;

/// <summary>
/// Notices a desk screen plugged into this PC with USB debugging on, forwards the agent's port to
/// it (adb reverse) and pairs it by itself for metrics only. The screen then reads the PC over the
/// cable; without it, it finds the PC on Wi-Fi. Needs adb from Android SDK platform-tools.
/// </summary>
public sealed class AdbBridge(AgentService service, int port, string logFile)
{
    public const string ScreenPackage = "local.deskdisplay.tablet";
    private const string ScreenActivity = ScreenPackage + "/.TabletActivity";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ForwardCheck = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PairRetry = TimeSpan.FromMinutes(1);
    private const int PairAttempts = 3;

    private readonly Dictionary<string, Session> sessions = new();
    private string? adb;
    private DateTimeOffset adbSearchedAt;
    private string status = "";

    /// <summary>One line for the agent window; each change also goes to usb.log for support.</summary>
    public string Status
    {
        get { lock (sessions) return status; }
        private set
        {
            lock (sessions)
            {
                if (status == value) return;
                status = value;
            }
            try { File.AppendAllText(logFile, $"{DateTimeOffset.Now:O} {value}{Environment.NewLine}"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Session
    {
        public bool? HasScreen;
        public DateTimeOffset ForwardCheckedAt;
        public bool Forwarded;
        public int PairAttempts;
        public DateTimeOffset NextPair;
        /// <summary>Paired while plugged in: a later revoke is respected until the cable is replugged.</summary>
        public bool PairedThisTime;
    }

    public async Task RunAsync(CancellationToken cancellation)
    {
        using var ticker = new PeriodicTimer(Interval);
        do
        {
            try { await ScanAsync(cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception ex) { Status = "Ошибка adb: " + ex.Message; }
        }
        while (await WaitAsync(ticker, cancellation));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer ticker, CancellationToken cancellation)
    {
        try { return await ticker.WaitForNextTickAsync(cancellation); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task ScanAsync(CancellationToken cancellation)
    {
        if (!service.State.UsbScreens) { sessions.Clear(); Status = "Автоподключение по USB выключено."; return; }
        var now = DateTimeOffset.UtcNow;
        if (adb is null && now - adbSearchedAt > TimeSpan.FromMinutes(1)) { adb = FindAdb(); adbSearchedAt = now; }
        if (adb is null) { Status = "adb не найден: установи Android SDK Platform-Tools, чтобы подключать экран по USB."; return; }

        var listing = await RunAsync(cancellation, "devices");
        if (listing is null) { Status = "adb не отвечает."; return; }
        var serials = listing.Split('\n').Skip(1).Select(x => x.Trim().Split('\t'))
            .Where(x => x.Length == 2 && x[1] == "device").Select(x => x[0]).ToArray();
        foreach (var gone in sessions.Keys.Except(serials).ToArray()) sessions.Remove(gone);

        var screens = new List<string>();
        foreach (var serial in serials)
        {
            if (!sessions.TryGetValue(serial, out var session)) sessions[serial] = session = new Session();
            session.HasScreen ??= (await RunAsync(cancellation, "-s", serial, "shell", "pm", "path", ScreenPackage))?.Contains("package:");
            if (session.HasScreen != true) continue;

            // The forward is lost when the adb server restarts, so it is set again now and then, not only
            // on plug-in. Never "reverse --list": on Android 5.1 it is a protocol fault that restarts the
            // device's adbd and drops the whole USB connection. Setting the same forward again is harmless.
            if (!session.Forwarded || now - session.ForwardCheckedAt > ForwardCheck)
            {
                session.Forwarded = await RunAsync(cancellation, "-s", serial, "reverse", $"tcp:{port}", $"tcp:{port}") is not null;
                session.ForwardCheckedAt = now;
            }
            if (!session.Forwarded) { screens.Add($"{serial}: не удалось пробросить порт"); continue; }

            var paired = service.HasUsbScreen(serial);
            if (paired) session.PairedThisTime = true;
            else if (!session.PairedThisTime && session.PairAttempts < PairAttempts && now >= session.NextPair)
            {
                // The code goes straight to the screen over adb and is accepted only through the forward.
                var code = service.BeginUsbPairing(serial);
                await RunAsync(cancellation, "-s", serial, "shell", "am", "start", "-n", ScreenActivity, "--es", "pair", code);
                session.PairAttempts++;
                session.NextPair = now + PairRetry;
            }
            screens.Add(paired ? $"{serial}: подключён по USB" : session.PairedThisTime ? $"{serial}: доступ отозван, переподключи кабель"
                : session.PairAttempts >= PairAttempts ? $"{serial}: не привязался, проверь, что приложение экрана запускается" : $"{serial}: привязываю…");
        }
        Status = screens.Count == 0 ? "Экран по USB не подключён." : "Экран " + string.Join("; ", screens) + ".";
    }

    /// <summary>
    /// adb from PATH first, the one the terminal and scrcpy use, then the Android SDK. Two adb
    /// versions restart each other's server, and a restarted server drops the forward.
    /// </summary>
    public static string? FindAdb()
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                var candidate = Path.Combine(folder.Trim().Trim('"'), "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        var roots = new[] { Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk") };
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var candidate = Path.Combine(root, "platform-tools", "adb.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private async Task<string?> RunAsync(CancellationToken cancellation, params string[] arguments)
    {
        var start = new ProcessStartInfo(adb!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception) { adb = null; return null; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            return process.ExitCode == 0 ? (await output).Replace("\r", "") : null;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }
}
