using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Pult.Agent;

internal static class IntegrationCheck
{
    public static async Task Run(AgentHost host, string directory)
    {
        await host.StartAsync(true, 47599);
        using var handler = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && Convert.ToHexString(SHA256.HashData(cert.RawData)) == host.Fingerprint };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://127.0.0.1:47599"), Timeout = TimeSpan.FromSeconds(10) };
        var checks = new List<string>();
        void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); checks.Add(label); }
        using (var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        using (var client = new UdpClient(AddressFamily.InterNetwork))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var endpoint = (IPEndPoint)listener.Client.LocalEndPoint!;
            static byte[] Request(Guid id) => System.Text.Encoding.UTF8.GetBytes($"PULT_DISCOVER_V1:{id}");
            // Queue a request and close its source port before the listener can reply.
            using (var gone = new UdpClient(AddressFamily.InterNetwork))
                await gone.SendAsync(Request(Guid.NewGuid()), endpoint, timeout.Token);
            var loop = host.DiscoverAsync(listener, timeout.Token);
            try
            {
                await Task.Delay(150, timeout.Token);
                for (int i = 0; i < 2; i++)
                {
                    var id = Guid.NewGuid();
                    await client.SendAsync(Request(id), endpoint, timeout.Token);
                    var reply = await client.ReceiveAsync(timeout.Token);
                    using var json = JsonDocument.Parse(reply.Buffer);
                    Check(reply.RemoteEndPoint.Equals(endpoint) && json.RootElement.GetProperty("requestId").GetGuid() == id
                        && json.RootElement.GetProperty("fingerprint").GetString() == host.Fingerprint,
                        $"UDP discovery after closed peer, request {i + 1}");
                }
            }
            finally
            {
                timeout.Cancel();
                try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            }
        }
        using (var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/pult.ico")).Stream)
        using (var original = new System.Drawing.Icon(iconStream, 32, 32))
        {
            foreach (var label in new[] { "30", "59с", "24ч" })
            {
                using var countdown = TimerTrayIcon.Create(label, "shutdown");
                using var bitmap = countdown.ToBitmap();
                bitmap.Save(Path.Combine(directory, $"tray-{label}.png"), System.Drawing.Imaging.ImageFormat.Png);
                Check(bitmap.Width == 32 && bitmap.Height == 32, $"tray icon {label} renders at full size");
            }
        }
        var unauthorized = await http.GetAsync("/api/status"); Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "status requires token");
        var info = await http.GetFromJsonAsync<AgentInfo>("/api/info", Protocol.Json); Check(info?.Fingerprint == host.Fingerprint, "HTTPS identity");
        var (code, _) = host.Service.BeginPairing();
        var pairResponse = await http.PostAsJsonAsync("/api/pair", new PairRequest(code, "Integration phone")); pairResponse.EnsureSuccessStatusCode();
        var pair = await pairResponse.Content.ReadFromJsonAsync<PairResult>(Protocol.Json) ?? throw new Exception("pair response");
        Check(host.Service.Authenticate(pair.Token) is not null, "one-time pairing");
        var replayPair = await http.PostAsJsonAsync("/api/pair", new PairRequest(code, "Replay")); Check(replayPair.StatusCode == HttpStatusCode.Unauthorized, "pairing code cannot be reused");
        http.DefaultRequestHeaders.Authorization = new("Bearer", pair.Token);
        var command = new Command(Guid.NewGuid().ToString(), "volume", 61);
        var result = await http.PostAsJsonAsync("/api/command", command); result.EnsureSuccessStatusCode();
        var status = await http.GetFromJsonAsync<AgentStatus>("/api/status", Protocol.Json); Check(status?.Audio?.Volume == 61, "volume state through API");
        var repeated = await http.PostAsJsonAsync("/api/command", command); var repeatBody = await repeated.Content.ReadFromJsonAsync<CommandResult>(Protocol.Json); Check(repeatBody?.Duplicate == true, "duplicate requests not repeated");
        Check(status?.Outputs?.Length == 2 && status.Outputs.Any(x => x.Selected), "HTTPS exposes connected outputs");
        Check(status?.Wake is [{ Mac.Length: 17, Broadcast: "192.168.1.255" }] && status.Capabilities.Contains("wakeOnLan"), "HTTPS exposes wake target");
        var outputCommand = new Command(Guid.NewGuid().ToString(), "audioOutput", DeviceId:"demo-headphones");
        var outputResult = await http.PostAsJsonAsync("/api/command",outputCommand); outputResult.EnsureSuccessStatusCode();
        var outputStatus = await http.GetFromJsonAsync<AgentStatus>("/api/status",Protocol.Json);
        Check(outputStatus?.Outputs?.Single(x=>x.Selected).Id=="demo-headphones", "HTTPS changes selected output");
        var removedOutput = await http.PostAsJsonAsync("/api/command",new Command(Guid.NewGuid().ToString(),"audioOutput",DeviceId:"removed"));
        Check(removedOutput.StatusCode==HttpStatusCode.Conflict,"HTTPS rejects disconnected output");
        var invalid = await http.PostAsJsonAsync("/api/command", new Command(Guid.NewGuid().ToString(), "shell", 1)); Check(invalid.StatusCode == HttpStatusCode.BadRequest, "unknown command rejected");
        var timer = await http.PostAsJsonAsync("/api/command", new Command(Guid.NewGuid().ToString(), "timer", TimerAction: "lock", DurationSeconds: 120)); timer.EnsureSuccessStatusCode();
        var conflict = await http.PostAsJsonAsync("/api/command", new Command(Guid.NewGuid().ToString(), "timer", TimerAction: "shutdown", DurationSeconds: 60)); Check(conflict.StatusCode == HttpStatusCode.Conflict, "timer replacement requires consent");
        var cancel = await http.PostAsJsonAsync("/api/command", new Command(Guid.NewGuid().ToString(), "cancelTimer")); cancel.EnsureSuccessStatusCode();
        Check(host.Service.Status(AgentHost.Version).Timer is null, "timer cancellation");
        foreach(var action in new[]{"shutdown","restart","lock"})
        {
            var timerRequest = new Command(Guid.NewGuid().ToString(), "timer", TimerAction:action, DurationSeconds:120);
            var actionResponse = await http.PostAsJsonAsync("/api/command", timerRequest); actionResponse.EnsureSuccessStatusCode();
            var actionStatus = await http.GetFromJsonAsync<AgentStatus>("/api/status",Protocol.Json);
            Check(actionStatus?.Timer?.Action == action, $"HTTPS timer preserves {action}");
            var actionCancel = await http.PostAsJsonAsync("/api/command",new Command(Guid.NewGuid().ToString(),"cancelTimer")); actionCancel.EnsureSuccessStatusCode();
            Check(host.Service.LastTimerEvent?.Action == action && host.Service.LastTimerEvent.Event == "cancelled", $"HTTPS cancellation audit for {action}");
        }
        http.DefaultRequestHeaders.Add("Origin", "https://example.com"); var origin = await http.GetAsync("/api/status"); Check(origin.StatusCode == HttpStatusCode.Forbidden, "browser origins rejected"); http.DefaultRequestHeaders.Remove("Origin");
        Check((await http.GetAsync("/api/metrics")).StatusCode == HttpStatusCode.Forbidden, "ordinary phone tokens cannot read metrics");
        host.Service.Revoke(pair.PhoneId); var revoked = await http.GetAsync("/api/status"); Check(revoked.StatusCode == HttpStatusCode.Unauthorized, "revoked phone rejected");
        http.DefaultRequestHeaders.Authorization = null;
        Check((await http.GetAsync("/api/metrics")).StatusCode == HttpStatusCode.Unauthorized, "metrics require a token");
        Check(info!.Capabilities.Contains("metrics"), "agent advertises metrics");
        var (metricsCode, _) = host.Service.BeginPairing(metricsOnly: true);
        var wrongScope = await http.PostAsJsonAsync("/api/pair", new PairRequest(metricsCode, "Screen"));
        Check(wrongScope.StatusCode == HttpStatusCode.Unauthorized, "monitoring code cannot issue a control token");
        var monitorResponse = await http.PostAsJsonAsync("/api/pair", new PairRequest(metricsCode, "Screen", MetricsOnly: true));
        monitorResponse.EnsureSuccessStatusCode();
        var monitor = await monitorResponse.Content.ReadFromJsonAsync<PairResult>(Protocol.Json) ?? throw new Exception("monitor response");
        http.DefaultRequestHeaders.Authorization = new("Bearer", monitor.Token);
        Check(!host.Service.State.Phones.Any(x => x.Id == monitor.PhoneId) &&
            host.Service.State.MetricsDevices.Any(x => x.Id == monitor.PhoneId), "monitor token is outside the legacy control list");
        Check((await http.GetAsync("/api/status")).StatusCode == HttpStatusCode.Forbidden, "monitor token cannot read control status");
        Check((await http.PostAsJsonAsync("/api/command", command)).StatusCode == HttpStatusCode.Forbidden, "monitor token cannot control PC");
        MetricsSnapshot? snapshot = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var response = await http.GetAsync("/api/metrics");
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                await Task.Delay(150);
                continue;
            }
            response.EnsureSuccessStatusCode();
            snapshot = await response.Content.ReadFromJsonAsync<MetricsSnapshot>(Protocol.Json);
            break;
        }
        Check(snapshot is { Cpu: { UsagePercent: 23, TemperatureC: 55 }, Memory.UsedBytes: 15UL << 30,
            Gpus: [{ UsagePercent: 12, TemperatureC: 49, Memory.UsedBytes: 2UL << 30 }], Fps: { Current: 144, Low1Percent: 118, Game: "Тестовая игра" } } &&
            DateTimeOffset.UtcNow - snapshot.SampledAt < TimeSpan.FromSeconds(5), "metrics return all values, frame rate and a fresh timestamp");
        Check(RtssGame.CleanTitle("Cyberpunk 2077 (C) 2020 by CD Projekt RED") == "Cyberpunk 2077" &&
            RtssGame.CleanTitle("  PUBG: BATTLEGROUNDS  ") == "PUBG: BATTLEGROUNDS" && RtssGame.CleanTitle(" ") is null,
            "game titles drop copyright notes and blank names");
        var partialGpu = WindowsMetrics.ParseNvidia("GPU-test, [N/A], 42.5, 0, 12227, NVIDIA GeForce RTX 5070");
        Check(partialGpu is [{ UsagePercent: null, TemperatureC: 42.5, Memory: { UsedBytes: 0, TotalBytes: 12227UL << 20 } }],
            "unavailable NVIDIA fields stay null and measured zero stays zero");
        host.Service.Revoke(monitor.PhoneId);
        Check((await http.GetAsync("/api/metrics")).StatusCode == HttpStatusCode.Unauthorized, "revocation removes monitoring access");
        Check(!AgentHost.IsLocal(IPAddress.Parse("8.8.8.8")) && AgentHost.IsLocal(IPAddress.Parse("192.168.1.2")), "LAN address boundary");
        File.WriteAllText(Path.Combine(directory, "integration-result.json"), JsonSerializer.Serialize(new { passed = checks.Count, checks }, Protocol.Json));
    }
}
