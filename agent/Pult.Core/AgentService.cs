using System.Security.Cryptography;

namespace Pult.Core;

/// <summary>Serializes state changes, timer execution, pairing and request deduplication.</summary>
public sealed class AgentService
{
    private readonly object gate = new();
    private readonly IStateStore store;
    private readonly IComputer computer;
    private readonly TimeProvider time;
    private string? pairingCode;
    private DateTimeOffset pairingExpires;
    private bool pairingMetricsOnly;
    // The USB code never appears on screen: the agent hands it to the screen over adb, and only a
    // request through adb reverse (loopback) may use it.
    private string? usbCode;
    private string? usbSerial;
    private DateTimeOffset usbExpires;
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> attempts = new();
    private DateTimeOffset lastTick;
    public AgentState State { get; }
    public static readonly TimeSpan ErrorLifetime = TimeSpan.FromHours(1);
    private string? lastError;
    private DateTimeOffset lastErrorAt;
    /// <summary>Last agent error; stale errors expire so old problems are not shown forever.</summary>
    public string? LastError
    {
        get { lock (gate) return lastError is not null && time.GetUtcNow() - lastErrorAt < ErrorLifetime ? lastError : null; }
        private set { lock (gate) { lastError = value; lastErrorAt = time.GetUtcNow(); } }
    }

    public AgentService(IStateStore store, IComputer computer, TimeProvider? time = null)
    {
        this.store = store; this.computer = computer; this.time = time ?? TimeProvider.System;
        State = store.Load(); lastTick = this.time.GetUtcNow();
        // A persisted command may have run before an interrupted process could acknowledge it.
        if (State.Timer is { } job && job.DueAt <= lastTick)
        {
            LogTimer(job, "skipped");
            State.Timer = null; LastError = "Пропущенный таймер отменён после запуска агента.";
        }
        foreach (var receipt in State.Receipts.Where(x => x.Status == "pending").ToArray())
            ReplaceReceipt(receipt with { Status = "unknown" });
        if (store.RecoveryNote is { } note) LastError = note;
        store.Save(State);
    }

    /// <summary>Cheap state for frequent UI refresh: no audio device enumeration.</summary>
    public (TimerJob? Timer, string? Error) Snapshot() { lock (gate) return (State.Timer, LastError); }

    public (string Code, DateTimeOffset Expires) BeginPairing(bool metricsOnly = false)
    {
        lock (gate)
        {
            pairingCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            pairingExpires = time.GetUtcNow().AddMinutes(2);
            pairingMetricsOnly = metricsOnly;
            return (pairingCode, pairingExpires);
        }
    }

    /// <summary>A one-time metrics-only code for the screen with this adb serial; it replaces any earlier USB code.</summary>
    public string BeginUsbPairing(string serial)
    {
        lock (gate)
        {
            usbCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            usbSerial = serial;
            usbExpires = time.GetUtcNow().AddMinutes(2);
            return usbCode;
        }
    }

    public bool HasUsbScreen(string serial) { lock (gate) return State.MetricsDevices.Any(x => x.UsbSerial == serial); }

    public void SetUsbScreens(bool enabled) { lock (gate) { State.UsbScreens = enabled; store.Save(State); } }

    public PairResult Pair(PairRequest request, string address, AgentInfo info)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            foreach (var key in attempts.Where(x => now - x.Value.Start > TimeSpan.FromMinutes(2)).Select(x => x.Key).ToArray()) attempts.Remove(key);
            // Include a global limit to prevent bypass via several source addresses.
            foreach (var key in new[] { address, "*" })
            {
                var attempt = attempts.GetValueOrDefault(key, (Start: now, Count: 0));
                attempts[key] = (attempt.Start, attempt.Count + 1);
                if (attempt.Count >= (key == "*" ? 20 : 5)) throw new RequestException(429, "Слишком много попыток. Подожди две минуты.");
            }
            if (usbCode is not null && now < usbExpires && request.MetricsOnly && !string.IsNullOrWhiteSpace(request.Code) &&
                System.Net.IPAddress.TryParse(address, out var source) && System.Net.IPAddress.IsLoopback(source) &&
                Protocol.Equal(usbCode, request.Code))
                return PairUsb(request, info, now);
            if (string.IsNullOrWhiteSpace(request.Code) || pairingCode is null || now >= pairingExpires ||
                request.MetricsOnly != pairingMetricsOnly || !Protocol.Equal(pairingCode, request.Code))
                throw new RequestException(401, "Код неверный или истёк. Создай новый код на ПК.");
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 80) throw new RequestException(400, "Укажи название телефона до 80 символов.");
            // Older agents only read Phones, so a downgrade cannot grant control to a monitoring token.
            var devices = pairingMetricsOnly ? State.MetricsDevices : State.Phones;
            if (devices.Count >= 20) throw new RequestException(409, "Сначала удали одно из привязанных устройств.");
            var token = Protocol.Token();
            var phone = new Phone(Guid.NewGuid().ToString("N"), request.Name.Trim(), Protocol.Hash(token), now, pairingMetricsOnly);
            devices.Add(phone);
            try { store.Save(State); } catch { devices.Remove(phone); throw; }
            pairingCode = null;
            return new(token, phone.Id, info);
        }
    }

    /// <summary>
    /// Pairs the USB screen. A screen paired again replaces its earlier entry, including one
    /// paired by hand under the same name, so replugging never piles up devices.
    /// </summary>
    private PairResult PairUsb(PairRequest request, AgentInfo info, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 80) throw new RequestException(400, "Укажи название устройства до 80 символов.");
        var serial = usbSerial!;
        var name = request.Name.Trim();
        var replaced = State.MetricsDevices.Where(x => x.UsbSerial == serial || x.UsbSerial is null && x.Name == name).ToList();
        if (State.MetricsDevices.Count - replaced.Count >= 20) throw new RequestException(409, "Сначала удали одно из привязанных устройств.");
        var token = Protocol.Token();
        var screen = new Phone(Guid.NewGuid().ToString("N"), name, Protocol.Hash(token), now, MetricsOnly: true, UsbSerial: serial);
        State.MetricsDevices.RemoveAll(replaced.Contains);
        State.MetricsDevices.Add(screen);
        try { store.Save(State); }
        catch { State.MetricsDevices.Remove(screen); State.MetricsDevices.AddRange(replaced); throw; }
        usbCode = null; usbSerial = null;
        return new(token, screen.Id, info);
    }

    public Phone? Authenticate(string token)
    {
        if (token.Length != 64) return null;
        var hash = Protocol.Hash(token);
        lock (gate) return State.Phones.Concat(State.MetricsDevices).FirstOrDefault(x => Protocol.Equal(x.TokenHash, hash));
    }

    public Phone[] Phones { get { lock (gate) return State.Phones.Concat(State.MetricsDevices).ToArray(); } }
    public void Revoke(string id)
    {
        lock (gate)
        {
            State.Phones.RemoveAll(x => x.Id == id);
            State.MetricsDevices.RemoveAll(x => x.Id == id);
            store.Save(State);
        }
    }
    public TimerEvent? LastTimerEvent { get { lock(gate) return State.TimerEvents.LastOrDefault(); } }
    public TimerEvent[] TimerHistory { get { lock(gate) return State.TimerEvents.AsEnumerable().Reverse().ToArray(); } }
    public void CancelTimerLocal() { lock (gate) { if(State.Timer is {} timer)LogTimer(timer, "cancelled"); State.Timer = null; store.Save(State); LastError = null; } }
    private void LogTimer(TimerJob job, string action)
    {
        State.TimerEvents.Add(new(time.GetUtcNow(), job.Id, job.Action, action));
        if(State.TimerEvents.Count > 30)State.TimerEvents.RemoveRange(0, State.TimerEvents.Count - 30);
    }
    public void SaveSettings(string name, string theme, bool updates)
    {
        lock (gate)
        {
            State.Name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim()[..Math.Min(name.Trim().Length, 80)];
            State.Theme = Themes.Normalize(theme);
            State.CheckUpdates = updates; store.Save(State);
        }
    }

    public AgentStatus Status(string version)
    {
        lock (gate)
        {
            AudioState? audio = null; string? error = LastError;
            try { audio = computer.GetAudio(); } catch { error ??= "Аудиоустройство сейчас недоступно."; }
            AudioOutput[] outputs = [];
            try { outputs = computer.GetOutputs(); } catch { error ??= "Список устройств вывода сейчас недоступен."; }
            WakeTarget[] wake = [];
            try { wake = computer.GetWakeTargets(); } catch { /* The phone keeps the last known wake address. */ }
            return new(State.Name, version, Protocol.Version, Protocol.Capabilities, State.Timer, audio, error, outputs, wake);
        }
    }

    public CommandResult Execute(Phone phone, Command request)
    {
        lock (gate)
        {
            if (phone.MetricsOnly) throw new RequestException(403, "У устройства есть доступ только к метрикам.");
            if (!State.Phones.Any(x => x.Id == phone.Id)) throw new RequestException(401, "Доступ телефона отозван.");
            if (!Guid.TryParse(request.RequestId, out _)) throw new RequestException(400, "Нужен идентификатор запроса UUID.");
            Validate(request);
            var hash = Protocol.Hash(System.Text.Json.JsonSerializer.Serialize(request with { RequestId = "" }, Protocol.Json));
            var previous = State.Receipts.FirstOrDefault(x => x.Id == request.RequestId && x.PhoneId == phone.Id);
            if (previous is not null)
            {
                if (previous.PayloadHash != hash) throw new RequestException(409, "Идентификатор уже использован для другой команды.");
                if (previous.Status != "done") throw new RequestException(409, "Результат предыдущей попытки неизвестен. Проверь состояние ПК; команда не повторена.");
                return new(true, true, "Команда уже принята.");
            }
            if (request.Action == "timer" && State.Timer is not null && !request.Replace)
                throw new RequestException(409, "Таймер уже запущен. Подтверди его замену.");
            var receipt = new Receipt(request.RequestId, phone.Id, hash, time.GetUtcNow(), "pending");
            State.Receipts.Add(receipt);
            if (State.Receipts.Count > 1000) State.Receipts.RemoveRange(0, State.Receipts.Count - 1000);
            // Persist intent before invoking the OS; a crash must never cause a second shutdown/toggle.
            store.Save(State);
            try
            {
                if (request.Action == "timer")
                {
                    if(State.Timer is {} previousTimer) LogTimer(previousTimer, "replaced");
                    State.Timer = new(Guid.NewGuid().ToString("N"), request.TimerAction!, time.GetUtcNow().AddSeconds(request.DurationSeconds!.Value));
                    LogTimer(State.Timer, "scheduled");
                }
                else if (request.Action == "cancelTimer") { if(State.Timer is {} cancelled)LogTimer(cancelled, "cancelled"); State.Timer = null; }
                else if (request.Action == "audioOutput") computer.SetOutput(request.DeviceId!);
                else computer.Execute(request.Action, request.Value);
                ReplaceReceipt(receipt with { Status = "done" }); store.Save(State); LastError = null;
                return new(true, false, "Команда принята.");
            }
            catch
            {
                ReplaceReceipt(receipt with { Status = "unknown" });
                try { store.Save(State); } catch { /* Preserve original failure. */ }
                throw;
            }
        }
    }

    private static void Validate(Command request)
    {
        if (request.Action != "audioOutput" && request.DeviceId is not null)
            throw new RequestException(400, "Устройство допустимо только для команды audioOutput.");
        if (request.Action != "timer" && (request.TimerAction is not null || request.DurationSeconds is not null || request.Replace))
            throw new RequestException(400, "Параметры таймера допустимы только для команды timer.");
        switch (request.Action)
        {
            case "audioOutput":
                if (request.Value is not null || string.IsNullOrWhiteSpace(request.DeviceId) || request.DeviceId.Length > 512 || request.DeviceId.Contains('\0'))
                    throw new RequestException(400, "Выбери устройство вывода из списка.");
                break;
            case "shutdown": case "restart": case "lock": case "playPause": case "cancelTimer":
                if (request.Value is not null) throw new RequestException(400, "Эта команда не принимает значение."); break;
            case "volume":
                if (request.Value is not >= 0 or not <= 100) throw new RequestException(400, "Громкость должна быть от 0 до 100."); break;
            case "volumeStep":
                if (request.Value is not (-5 or 5)) throw new RequestException(400, "Шаг громкости: −5 или +5."); break;
            case "timer":
                if (request.Value is not null || request.DurationSeconds is not >= 1 or not <= 86400 || request.TimerAction is not ("shutdown" or "restart" or "lock"))
                    throw new RequestException(400, "Таймер: от 1 секунды до 24 часов.");
                break;
            default: throw new RequestException(400, "Неизвестная команда.");
        }
    }

    public void Tick()
    {
        lock (gate)
        {
            var now = time.GetUtcNow(); var gap = now - lastTick; lastTick = now;
            if (State.Timer is not { } job || job.DueAt > now) return;
            State.Timer = null;
            if (gap > TimeSpan.FromSeconds(30)) { LogTimer(job, "skipped"); store.Save(State); LastError = "Таймер пропущен во время сна или остановки агента и отменён."; return; }
            LogTimer(job, "dispatched"); store.Save(State);
            try { computer.Execute(job.Action, null); LastError = null; }
            catch (Exception ex) { LogTimer(job, "failed"); store.Save(State); LastError = $"Не удалось выполнить таймер: {ex.Message}"; }
        }
    }
    private void ReplaceReceipt(Receipt receipt)
    {
        var index = State.Receipts.FindIndex(x => x.Id == receipt.Id && x.PhoneId == receipt.PhoneId);
        if (index >= 0) State.Receipts[index] = receipt;
    }
}
