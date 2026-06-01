using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<WorkflowMetrics>();
builder.Services.AddSingleton<ServiceHealth>();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new
{
    service = "meeting-room-booking-workflow",
    endpoints = new[]
    {
        "POST /booking/events",
        "GET /booking/{processKey}",
        "GET /health/live",
        "GET /health/ready",
        "GET /metrics",
        "POST /admin/degradation/{enabled}"
    }
}));

app.MapPost("/booking/events", (BookingEventRequest request, BookingStore store, WorkflowMetrics metrics, ServiceHealth health, ILoggerFactory loggerFactory) =>
{
    var logger = loggerFactory.CreateLogger("BookingWorkflow");
    var validationError = request.Validate();

    if (validationError is not null)
    {
        metrics.ErrorTransitions.Add(1);
        LogWorkflow(logger, LogLevel.Warning, request.CorrelationIdOrGenerated(), request.ProcessKey ?? "unknown", request.IdempotencyKey ?? "unknown", request.Event ?? "unknown", "validation_failed", validationError);
        return Results.BadRequest(new ErrorResponse(request.CorrelationIdOrGenerated(), validationError));
    }

    var correlationId = request.CorrelationIdOrGenerated();
    var process = store.GetOrCreate(request.ProcessKey!);
    var stopwatch = Stopwatch.StartNew();

    lock (process.SyncRoot)
    {
        if (process.ProcessedEvents.TryGetValue(request.IdempotencyKey!, out var previousResult))
        {
            metrics.DuplicateDeliveries.Add(1);
            LogWorkflow(logger, LogLevel.Information, correlationId, request.ProcessKey!, request.IdempotencyKey!, request.Event!, "duplicate_delivery", "Event was already processed, state was not changed.");

            return Results.Ok(new WorkflowResponse(
                correlationId,
                request.ProcessKey!,
                previousResult.State,
                previousResult.Message,
                Duplicate: true,
                Compensated: previousResult.Compensated));
        }

        var transition = BookingWorkflow.Apply(process, request.Event!, request.FailStep, request.FailReason, metrics, health);
        stopwatch.Stop();
        metrics.RecordLatency(request.Event!, stopwatch.Elapsed);

        if (!transition.Success)
        {
            metrics.ErrorTransitions.Add(1);
            process.ProcessedEvents[request.IdempotencyKey!] = new ProcessedEventResult(process.State, transition.Message, transition.Compensated);

            LogWorkflow(logger, LogLevel.Error, correlationId, request.ProcessKey!, request.IdempotencyKey!, request.Event!, transition.Action, transition.Message);

            return Results.BadRequest(new WorkflowResponse(
                correlationId,
                request.ProcessKey!,
                process.State,
                transition.Message,
                Duplicate: false,
                Compensated: transition.Compensated));
        }

        metrics.SuccessfulTransitions.Add(1);
        process.ProcessedEvents[request.IdempotencyKey!] = new ProcessedEventResult(process.State, transition.Message, transition.Compensated);

        LogWorkflow(logger, LogLevel.Information, correlationId, request.ProcessKey!, request.IdempotencyKey!, request.Event!, transition.Action, transition.Message);

        return Results.Ok(new WorkflowResponse(
            correlationId,
            request.ProcessKey!,
            process.State,
            transition.Message,
            Duplicate: false,
            Compensated: transition.Compensated));
    }
});

app.MapGet("/booking/{processKey}", (string processKey, BookingStore store) =>
{
    var process = store.TryGet(processKey);

    if (process is null)
    {
        return Results.NotFound(new { message = "Process was not found." });
    }

    return Results.Ok(new
    {
        process.ProcessKey,
        process.State,
        process.ReservedRoom,
        processedEvents = process.ProcessedEvents.Count,
        history = process.History
    });
});

app.MapGet("/health/live", () => Results.Ok(new
{
    status = "live",
    checkedAtUtc = DateTimeOffset.UtcNow
}));

app.MapGet("/health/ready", (ServiceHealth health) =>
{
    if (health.CriticalDegradation)
    {
        return Results.Json(new
        {
            status = "not_ready",
            reason = health.DegradationReason,
            checkedAtUtc = DateTimeOffset.UtcNow
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Ok(new
    {
        status = "ready",
        checkedAtUtc = DateTimeOffset.UtcNow
    });
});

app.MapGet("/metrics", (WorkflowMetrics metrics) => Results.Text(metrics.ToPrometheusText(), "text/plain; version=0.0.4; charset=utf-8"));

app.MapPost("/admin/degradation/{enabled:bool}", (bool enabled, ServiceHealth health) =>
{
    if (enabled)
    {
        health.MarkCritical("Manual critical degradation for readiness demonstration.");
    }
    else
    {
        health.ClearCritical();
    }

    return Results.Ok(new
    {
        criticalDegradation = health.CriticalDegradation,
        reason = health.DegradationReason
    });
});

app.Run();

static void LogWorkflow(ILogger logger, LogLevel level, string correlationId, string processKey, string idempotencyKey, string eventName, string action, string message)
{
    logger.Log(level,
        "correlationId={CorrelationId} processKey={ProcessKey} idempotencyKey={IdempotencyKey} event={Event} action={Action} message={Message}",
        correlationId,
        processKey,
        idempotencyKey,
        eventName,
        action,
        message);
}

public sealed class BookingStore
{
    private readonly ConcurrentDictionary<string, BookingProcess> _processes = new();

    public BookingProcess GetOrCreate(string processKey) =>
        _processes.GetOrAdd(processKey, key => new BookingProcess(key));

    public BookingProcess? TryGet(string processKey) =>
        _processes.TryGetValue(processKey, out var process) ? process : null;
}

public sealed class BookingProcess(string processKey)
{
    public object SyncRoot { get; } = new();
    public string ProcessKey { get; } = processKey;
    public BookingState State { get; set; } = BookingState.New;
    public bool ReservedRoom { get; set; }
    public Dictionary<string, ProcessedEventResult> ProcessedEvents { get; } = new();
    public List<string> History { get; } = new();
}

public static class BookingWorkflow
{
    public static TransitionResult Apply(BookingProcess process, string eventName, bool failStep, string? failReason, WorkflowMetrics metrics, ServiceHealth health)
    {
        var requestedEvent = ParseEvent(eventName);

        if (requestedEvent is null)
        {
            return TransitionResult.Failed("invalid_event", $"Unknown event '{eventName}'.");
        }

        if (failStep)
        {
            health.RegisterStepFailure();
        }

        else
        {
            health.RegisterStepSuccess();
        }

        return requestedEvent.Value switch
        {
            BookingEvent.AcceptRequest => AcceptRequest(process),
            BookingEvent.ReserveRoom => ReserveRoom(process, failStep, failReason),
            BookingEvent.NotifyOwner => NotifyOwner(process, failStep, failReason, metrics),
            BookingEvent.ConfirmBooking => ConfirmBooking(process, failStep, failReason),
            _ => TransitionResult.Failed("invalid_event", $"Unknown event '{eventName}'.")
        };
    }

    private static TransitionResult AcceptRequest(BookingProcess process)
    {
        if (process.State != BookingState.New)
        {
            return TransitionResult.Failed("transition_rejected", $"AcceptRequest is allowed only from New, current state is {process.State}.");
        }

        process.State = BookingState.RequestAccepted;
        process.History.Add("New -> RequestAccepted by AcceptRequest");
        return TransitionResult.Ok("transition", "Booking request was accepted.");
    }

    private static TransitionResult ReserveRoom(BookingProcess process, bool failStep, string? failReason)
    {
        if (process.State != BookingState.RequestAccepted)
        {
            return TransitionResult.Failed("transition_rejected", $"ReserveRoom is allowed only from RequestAccepted, current state is {process.State}.");
        }
        if (failStep)
        {
            return TransitionResult.Failed("step_failed", failReason ?? "Room reservation step failed before changing state.");
        }

        process.ReservedRoom = true;
        process.State = BookingState.RoomReserved;
        process.History.Add("RequestAccepted -> RoomReserved by ReserveRoom");
        return TransitionResult.Ok("transition", "Room was reserved.");
    }

    private static TransitionResult NotifyOwner(BookingProcess process, bool failStep, string? failReason, WorkflowMetrics metrics)
    {
        if (process.State != BookingState.RoomReserved)
        {
            return TransitionResult.Failed("transition_rejected", $"NotifyOwner is allowed only from RoomReserved, current state is {process.State}.");
        }
        if (failStep)
        {
            process.ReservedRoom = false;
            process.State = BookingState.Compensated;
            process.History.Add("RoomReserved -> Compensated by NotifyOwner failure; compensation ReleaseRoom executed");
            metrics.Compensations.Add(1);
            return TransitionResult.Failed("compensation", failReason ?? "Owner notification failed. Compensation released the reserved room.", compensated: true);
        }

        process.State = BookingState.OwnerNotified;
        process.History.Add("RoomReserved -> OwnerNotified by NotifyOwner");
        return TransitionResult.Ok("transition", "Room owner was notified.");
    }

    private static TransitionResult ConfirmBooking(BookingProcess process, bool failStep, string? failReason)
    {
        if (process.State != BookingState.OwnerNotified)
        {
            return TransitionResult.Failed("transition_rejected", $"ConfirmBooking is allowed only from OwnerNotified, current state is {process.State}.");
        }
        if (failStep)
        {
            return TransitionResult.Failed("step_failed", failReason ?? "Booking confirmation step failed before changing state.");
        }

        process.State = BookingState.Confirmed;
        process.History.Add("OwnerNotified -> Confirmed by ConfirmBooking");
        return TransitionResult.Ok("transition", "Booking was confirmed.");
    }

    private static BookingEvent? ParseEvent(string eventName) =>
        Enum.TryParse<BookingEvent>(eventName, ignoreCase: true, out var parsed) ? parsed : null;
}

public sealed class WorkflowMetrics
{
    private readonly ConcurrentDictionary<string, StepLatency> _latencies = new(StringComparer.OrdinalIgnoreCase);

    public Counter SuccessfulTransitions { get; } = new();
    public Counter ErrorTransitions { get; } = new();
    public Counter DuplicateDeliveries { get; } = new();
    public Counter Compensations { get; } = new();

    public void RecordLatency(string step, TimeSpan elapsed)
    {
        var latency = _latencies.GetOrAdd(step, _ => new StepLatency());
        latency.Record(elapsed);
    }

    public string ToPrometheusText()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# TYPE booking_successful_transitions_total counter");
        builder.AppendLine($"booking_successful_transitions_total {SuccessfulTransitions.Value}");
        builder.AppendLine("# TYPE booking_error_transitions_total counter");
        builder.AppendLine($"booking_error_transitions_total {ErrorTransitions.Value}");
        builder.AppendLine("# TYPE booking_duplicate_deliveries_total counter");
        builder.AppendLine($"booking_duplicate_deliveries_total {DuplicateDeliveries.Value}");
        builder.AppendLine("# TYPE booking_compensations_total counter");
        builder.AppendLine($"booking_compensations_total {Compensations.Value}");
        builder.AppendLine("# TYPE booking_step_latency_ms gauge");

        foreach (var pair in _latencies.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            var snapshot = pair.Value.Snapshot();
            builder.AppendLine($"booking_step_latency_ms{{step=\"{pair.Key}\",kind=\"avg\"}} {snapshot.AverageMilliseconds:F2}");
            builder.AppendLine($"booking_step_latency_ms{{step=\"{pair.Key}\",kind=\"last\"}} {snapshot.LastMilliseconds:F2}");
            builder.AppendLine($"booking_step_latency_count{{step=\"{pair.Key}\"}} {snapshot.Count}");
        }

        return builder.ToString();
    }
}

public sealed class Counter
{
    private long _value;
    public long Value => Interlocked.Read(ref _value);
    public void Add(long value) => Interlocked.Add(ref _value, value);
}

public sealed class StepLatency
{
    private long _count;
    private long _totalTicks;
    private long _lastTicks;

    public void Record(TimeSpan elapsed)
    {
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _totalTicks, elapsed.Ticks);
        Interlocked.Exchange(ref _lastTicks, elapsed.Ticks);
    }

    public StepLatencySnapshot Snapshot()
    {
        var count = Interlocked.Read(ref _count);
        var totalTicks = Interlocked.Read(ref _totalTicks);
        var lastTicks = Interlocked.Read(ref _lastTicks);
        var averageTicks = count == 0 ? 0 : totalTicks / count;

        return new StepLatencySnapshot(
            Count: count,
            AverageMilliseconds: TimeSpan.FromTicks(averageTicks).TotalMilliseconds,
            LastMilliseconds: TimeSpan.FromTicks(lastTicks).TotalMilliseconds);
    }
}

public sealed class ServiceHealth
{
    private int _consecutiveFailures;

    public bool CriticalDegradation { get; private set; }
    public string? DegradationReason { get; private set; }

    public void RegisterStepFailure()
    {
        if (Interlocked.Increment(ref _consecutiveFailures) >= 3)
        {
            MarkCritical("Three workflow step failures happened in a row.");
        }
    }

    public void RegisterStepSuccess() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public void MarkCritical(string reason)
    {
        CriticalDegradation = true;
        DegradationReason = reason;
    }

    public void ClearCritical()
    {
        CriticalDegradation = false;
        DegradationReason = null;
        Interlocked.Exchange(ref _consecutiveFailures, 0);
    }
}

public sealed record BookingEventRequest(
    string? ProcessKey,
    string? IdempotencyKey,
    string? CorrelationId,
    string? Event,
    bool FailStep = false,
    string? FailReason = null)
{
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ProcessKey))
        {
            return "processKey is required.";
        }
        if (string.IsNullOrWhiteSpace(IdempotencyKey))
        {
            return "idempotencyKey is required.";
        }
        if (string.IsNullOrWhiteSpace(Event))
        {
            return "event is required.";
        }

        return null;
    }

    public string CorrelationIdOrGenerated() =>
        string.IsNullOrWhiteSpace(CorrelationId) ? Guid.NewGuid().ToString("N") : CorrelationId!;
}

public sealed record WorkflowResponse(string CorrelationId, string ProcessKey, BookingState State, string Message, bool Duplicate, bool Compensated);
public sealed record ErrorResponse(string CorrelationId, string Message);
public sealed record ProcessedEventResult(BookingState State, string Message, bool Compensated);
public sealed record TransitionResult(bool Success, string Action, string Message, bool Compensated)
{
    public static TransitionResult Ok(string action, string message) => new(true, action, message, false);
    public static TransitionResult Failed(string action, string message, bool compensated = false) => new(false, action, message, compensated);
}
public sealed record StepLatencySnapshot(long Count, double AverageMilliseconds, double LastMilliseconds);

public enum BookingState
{
    New,
    RequestAccepted,
    RoomReserved,
    OwnerNotified,
    Confirmed,
    Compensated
}

public enum BookingEvent
{
    AcceptRequest,
    ReserveRoom,
    NotifyOwner,
    ConfirmBooking
}
