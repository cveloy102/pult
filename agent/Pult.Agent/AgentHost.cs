using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Pult.Agent;

public sealed class AgentHost : IAsyncDisposable
{
    public static readonly string Version = typeof(AgentHost).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    private WebApplication? server;
    private Task? discoveryTask;
    private volatile bool discoveryReady;
    private long lastDiscoveryLog = -60000;
    private readonly CancellationTokenSource cancellation = new();
    private Task? timerTask;
    private Task? metricsTask;
    private Task? usbTask;
    private readonly WindowsMetrics metrics;
    public AgentService Service { get; }
    /// <summary>The desk screen over USB; null in demo and test runs.</summary>
    public AdbBridge? Usb { get; private set; }
    private readonly X509Certificate2 certificate;
    private readonly string directory;
    public string Fingerprint { get; }
    public bool Running => server is not null;
    public bool DiscoveryRunning => discoveryReady && discoveryTask is { IsCompleted: false };
    public AgentInfo Info => new(Service.State.Name, Version, Protocol.Version, Protocol.Capabilities, Fingerprint);
    public static string[] Addresses => NetworkInterface.GetAllNetworkInterfaces()
        .Where(x => x.OperationalStatus == OperationalStatus.Up && x.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(x => x.GetIPProperties().UnicastAddresses).Select(x => x.Address)
        .Where(x => x.AddressFamily == AddressFamily.InterNetwork && IsLocal(x)).Select(x => x.ToString()).Distinct().ToArray();

    public AgentHost(string directory, bool demo)
    {
        Directory.CreateDirectory(directory);
        this.directory = directory;
        Service = new(new FileStateStore(Path.Combine(directory, "settings.json")), new WindowsComputer(demo));
        metrics = new(demo);
        certificate = CertificateStore.Load(directory);
        Fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }
    public async Task StartAsync(bool loopbackOnly = false, int port = Protocol.Port)
    {
        if (server is not null) return;
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 4096;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxConcurrentConnections = 64;
            options.Listen(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port, listen => { listen.Protocols = HttpProtocols.Http1; listen.UseHttps(certificate); });
        });
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!IsLocal(context.Connection.RemoteIpAddress) || context.Request.Headers.ContainsKey("Origin")) { context.Response.StatusCode = 403; return; }
            try { await next(context); }
            catch (RequestException ex) { context.Response.StatusCode = ex.Status; await context.Response.WriteAsJsonAsync(new { error = ex.Message }); }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "Некорректный запрос." }); }
            catch (Exception) { context.Response.StatusCode = 500; await context.Response.WriteAsJsonAsync(new { error = "Не удалось выполнить команду. Проверь состояние агента." }); }
        });
        app.MapGet("/api/info", () => Info);
        app.MapPost("/api/pair", (PairRequest request, HttpContext context) => { RequireJson(context); return Service.Pair(request, context.Connection.RemoteIpAddress!.ToString(), Info); });
        app.MapGet("/api/status", (HttpContext context) => { Authenticate(context, metricsOnly: false); return Service.Status(Version); });
        app.MapPost("/api/command", (Command command, HttpContext context) => { RequireJson(context); return Service.Execute(Authenticate(context), command); });
        app.MapGet("/api/metrics", (HttpContext context) =>
        {
            Authenticate(context, metricsOnly: true);
            return metrics.RequestSnapshot() is { } snapshot
                ? Results.Ok(snapshot)
                : Results.Json(new { error = "Первый замер ещё не готов." }, statusCode: 503);
        });
        try { await app.StartAsync(); server = app; }
        catch { await app.DisposeAsync(); throw; }
        metricsTask = Task.Run(() => metrics.RunAsync(cancellation.Token));
        timerTask = Task.Run(async () =>
        {
            using var ticker = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try { while (await ticker.WaitForNextTickAsync(cancellation.Token)) { try { Service.Tick(); } catch { /* Failed persistence must not execute a timer. Retry the tick. */ } } }
            catch (OperationCanceledException) { }
        });
        if (!loopbackOnly)
        {
            Usb = new AdbBridge(Service, port, Path.Combine(directory, "usb.log"));
            usbTask = Task.Run(() => Usb.RunAsync(cancellation.Token));
            discoveryTask = RunDiscoveryAsync(cancellation.Token);
        }
    }

    private void LogDiscoveryError(SocketException error)
    {
        long now = Environment.TickCount64;
        if (now - lastDiscoveryLog < 60000) return;
        lastDiscoveryLog = now;
        try
        {
            File.AppendAllText(Path.Combine(directory, "discovery.log"),
                $"{DateTimeOffset.Now:O} UDP {error.SocketErrorCode} ({error.ErrorCode}), retrying{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task RunDiscoveryAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var socket = new UdpClient(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
                    discoveryReady = true;
                    await DiscoverAsync(socket, token).ConfigureAwait(false);
                }
                catch (SocketException error) { LogDiscoveryError(error); }
                finally { discoveryReady = false; }
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task DiscoverAsync(UdpClient socket, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var packet = await socket.ReceiveAsync(token).ConfigureAwait(false);
                if (!IsLocal(packet.RemoteEndPoint.Address) || packet.Buffer.Length > 100) continue;
                var text = Encoding.UTF8.GetString(packet.Buffer);
                if (!text.StartsWith("PULT_DISCOVER_V1:") || !Guid.TryParse(text[17..], out _)) continue;
                var json = JsonSerializer.Serialize(new { requestId = text[17..], name = Info.Name, port = Protocol.Port, fingerprint = Fingerprint, protocol = Protocol.Version }, Protocol.Json);
                await socket.SendAsync(Encoding.UTF8.GetBytes(json), packet.RemoteEndPoint, token).ConfigureAwait(false);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Windows reports a closed UDP peer on the next receive. The listener is still usable.
                LogDiscoveryError(error);
            }
        }
    }
    private Phone Authenticate(HttpContext context, bool metricsOnly = false)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var phone = header.StartsWith("Bearer ", StringComparison.Ordinal) ? Service.Authenticate(header[7..]) : null;
        if (phone is null)
            throw new RequestException(401, "Устройство не привязано или доступ отозван.");
        if (phone.MetricsOnly != metricsOnly)
            throw new RequestException(403, metricsOnly ? "Подключи устройство в режиме мониторинга." : "У устройства есть доступ только к метрикам.");
        return phone;
    }
    private static void RequireJson(HttpContext context) { if (!context.Request.HasJsonContentType()) throw new RequestException(415, "Нужен запрос application/json."); }
    public static bool IsLocal(IPAddress? address)
    {
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4) return bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31 || bytes[0] == 169 && bytes[1] == 254;
        return address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;
    }
    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        if (discoveryTask is not null) await discoveryTask;
        if (timerTask is not null) await timerTask;
        if (usbTask is not null) await usbTask;
        if (metricsTask is not null)
        {
            try { await metricsTask; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        if (server is not null) { await server.StopAsync(); await server.DisposeAsync(); }
        cancellation.Dispose(); certificate.Dispose();
    }
}
