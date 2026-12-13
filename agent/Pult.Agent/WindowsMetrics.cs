using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Pult.Agent;

internal sealed record CpuMetrics(double? UsagePercent, double? TemperatureC);
internal sealed record MemoryMetrics(ulong UsedBytes, ulong TotalBytes);
internal sealed record GpuMetrics(string Id, string Name, double? UsagePercent, double? TemperatureC, MemoryMetrics? Memory);
internal sealed record FpsMetrics(double Current, double? Low1Percent, double? FrametimeMs, string? Game = null);
internal sealed record MetricsSnapshot(DateTimeOffset SampledAt, CpuMetrics Cpu, MemoryMetrics? Memory, GpuMetrics[] Gpus, FpsMetrics? Fps = null, CodexLimits? Codex = null);

internal sealed class WindowsMetrics(bool demo)
{
    private (long Idle, long Total)? previousCpuTimes;
    private readonly CodexAccount codex = new();
    private MetricsSnapshot? latest;
    private long activeUntil;

    private readonly SemaphoreSlim wake = new(0, 1);

    public MetricsSnapshot? RequestSnapshot()
    {
        var now = Environment.TickCount64;
        if (Interlocked.Exchange(ref activeUntil, now + 10_000) <= now)
        {
            // Sampling was paused: start now instead of on the next 2-second tick.
            try { wake.Release(); }
            catch (SemaphoreFullException) { }
        }
        return Volatile.Read(ref latest);
    }

    public Task RunAsync(CancellationToken cancellationToken) =>
        demo ? SampleLoopAsync(cancellationToken) :
            Task.WhenAll(SampleLoopAsync(cancellationToken), codex.RunAsync(cancellationToken));

    private async Task SampleLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Environment.TickCount64 < Interlocked.Read(ref activeUntil))
            {
                try
                {
                    Volatile.Write(ref latest, await SampleAsync(cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failed reading must not stop monitoring until the agent restarts.
                    Volatile.Write(ref latest, null);
                }
            }
            else
            {
                // GetSystemTimes is cheap: keep a baseline so the first reading after a pause has CPU load.
                ReadCpuUsage();
                Volatile.Write(ref latest, null);
            }
            await wake.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    public async Task<MetricsSnapshot> SampleAsync(CancellationToken cancellationToken)
    {
        if (demo)
            return new(DateTimeOffset.UtcNow, new(23, 55), new(15UL << 30, 31UL << 30),
                [new("demo-gpu", "Тестовая видеокарта", 12, 49, new(2UL << 30, 12UL << 30))], new(144, 118, 6.9, "Тестовая игра"),
                new(DateTimeOffset.UtcNow, "plus", new(48, 300, DateTimeOffset.UtcNow.AddHours(3)), new(34, 10080, DateTimeOffset.UtcNow.AddDays(5))));

        var afterburner = ReadAfterburner();
        var cpu = new CpuMetrics(ReadCpuUsage(), afterburner.CpuTemperature);
        var memory = ReadMemory();
        var sampledAt = DateTimeOffset.UtcNow;
        var gpus = await ReadNvidiaAsync(cancellationToken);
        // The game's name only matters while a frame rate is shown.
        var fps = afterburner.Fps is { } frames ? frames with { Game = RtssGame.Current() } : null;
        return new(sampledAt, cpu, memory, gpus, fps, codex.Latest);
    }

    private double? ReadCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            previousCpuTimes = null;
            return null;
        }

        var total = kernel + user; // Windows includes idle time in kernel time.
        var previous = previousCpuTimes;
        previousCpuTimes = (idle, total);
        if (previous is not { } last || total <= last.Total || idle < last.Idle)
            return null;

        return Math.Clamp(100 * (1 - (idle - last.Idle) / (double)(total - last.Total)), 0, 100);
    }

    private static MemoryMetrics? ReadMemory()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || memory.TotalPhysical == 0 || memory.AvailablePhysical > memory.TotalPhysical)
            return null;
        return new(memory.TotalPhysical - memory.AvailablePhysical, memory.TotalPhysical);
    }

    /// <summary>CPU temperature and, while RivaTuner Statistics Server sees a game, its frame rate.</summary>
    private static (double? CpuTemperature, FpsMetrics? Fps) ReadAfterburner()
    {
        // MAHM shared memory v2.0 from the MSI Afterburner SDK.
        const uint signature = 0x4D41484D;
        const uint cpuTemperature = 0x80;
        const uint framerate = 0x50, frametime = 0x51, framerateLow1 = 0x55;
        const int valueOffset = 5 * 260;
        const int gpuOffset = valueOffset + 16;
        const int sourceOffset = valueOffset + 20;
        try
        {
            using var mapping = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read);
            using var view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (view.Capacity < 32 || view.ReadUInt32(0) != signature || view.ReadUInt32(4) != 0x20000)
                return default;

            var headerSize = view.ReadUInt32(8);
            var count = view.ReadUInt32(12);
            var entrySize = view.ReadUInt32(16);
            var timestamp = view.ReadUInt32(20);
            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp;
            if (headerSize < 32 || entrySize < sourceOffset + sizeof(uint) || count > 1024 ||
                headerSize + (long)count * entrySize > view.Capacity || age is < -2 or > 10)
                return default;

            double? temperature = null, fps = null, low = null, time = null;
            for (var index = 0; index < count; index++)
            {
                var entry = headerSize + (long)index * entrySize;
                if (view.ReadUInt32(entry + gpuOffset) != uint.MaxValue)
                    continue; // Per-core and per-GPU rows; the totals have no index.
                var source = view.ReadUInt32(entry + sourceOffset);
                var value = view.ReadSingle(entry + valueOffset);
                // Afterburner writes FLT_MAX for "no data", e.g. frame rate with no game running.
                if (source == cpuTemperature) temperature ??= Range(value, -50, 150);
                else if (source == framerate) fps ??= Range(value, 0.1, 1000);
                else if (source == framerateLow1) low ??= Range(value, 0.1, 1000);
                else if (source == frametime) time ??= Range(value, 0.1, 10_000);
            }
            if (view.ReadUInt32(20) != timestamp || view.ReadUInt32(0) != signature)
                return default; // Afterburner rewrote the block while it was read.
            return (temperature, fps is { } current ? new FpsMetrics(current, low, time) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Afterburner is optional and may be closed or inaccessible.
        }
        return default;
    }

    private static double? Range(float value, double minimum, double maximum) =>
        float.IsFinite(value) && value >= minimum && value <= maximum ? value : null;

    private static async Task<GpuMetrics[]> ReadNvidiaAsync(CancellationToken cancellationToken)
    {
        var executable = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(executable))
            executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        if (!File.Exists(executable))
            return [];

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("--query-gpu=uuid,utilization.gpu,temperature.gpu,memory.used,memory.total,name");
        startInfo.ArgumentList.Add("--format=csv,noheader,nounits");
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return [];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(1.5));
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                return process.ExitCode == 0 ? ParseNvidia(output) : [];
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                cancellationToken.ThrowIfCancellationRequested();
                return [];
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return [];
        }
    }

    internal static GpuMetrics[] ParseNvidia(string output)
    {
        var gpus = new List<GpuMetrics>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(',', 6, StringSplitOptions.TrimEntries);
            if (fields.Length != 6 || !fields[0].StartsWith("GPU-", StringComparison.Ordinal) || fields[5].Length == 0)
                continue;

            const ulong bytesPerMiB = 1UL << 20;
            MemoryMetrics? memory = null;
            if (ulong.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var used) &&
                ulong.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var total) &&
                total > 0 && total <= ulong.MaxValue / bytesPerMiB && used <= total)
                memory = new(used * bytesPerMiB, total * bytesPerMiB);

            gpus.Add(new(fields[0], fields[5], ReadNumber(fields[1], 0, 100), ReadNumber(fields[2], -50, 150), memory));
        }
        return [.. gpus];
    }

    private static double? ReadNumber(string value, double minimum, double maximum) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
        double.IsFinite(number) && number >= minimum && number <= maximum ? number : null;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
