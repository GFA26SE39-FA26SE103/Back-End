using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Notifications;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Monitoring;

public sealed class SystemServiceProbe(IHttpClientFactory clients, AppDbContext db, IHostApplicationLifetime lifetime,
    FirebasePushSender push, IOptions<FirebaseOptions> firebase, IOptions<PushDeliveryOptions> delivery,
    ServiceHealthOptions options, IClock clock, StoreCalendar calendar, ILogger<SystemServiceProbe> log,
    IDistributedCache? cache = null) : IServiceProbe
{
    public async Task<ServiceCheck> Observe(string service, string reference, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        ServiceCondition status;
        string summary;
        try
        {
            (status, summary) = await Probe(service, budget.Token);
            if (status == ServiceCondition.HEALTHY && timer.ElapsedMilliseconds >= options.SlowMilliseconds)
                (status, summary) = (ServiceCondition.DEGRADED, "The response exceeded the slow-check threshold.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            status = ServiceCondition.UNAVAILABLE;
            summary = budget.IsCancellationRequested ? "The health check timed out." : "The dependency check failed.";
            log.LogWarning("Service probe {Service} failed ({ErrorType}), reference {Reference}", service, ex.GetType().Name, reference);
        }

        var at = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc)), calendar.TimeZone);
        var severity = status switch { ServiceCondition.UNAVAILABLE => "ERROR", ServiceCondition.DEGRADED => "WARNING", _ => "INFO" };
        var check = new ServiceCheck(service, status.ToString(), at, timer.ElapsedMilliseconds, severity, summary, reference);
        log.LogInformation("Service {Service} checked at {CheckedAt}: {Status}, {ResponseMs} ms, {Severity}, {Summary}, reference {Reference}",
            service, at, status, check.ResponseMs, severity, summary, reference);
        return check;
    }

    private async Task<(ServiceCondition, string)> Probe(string service, CancellationToken ct)
    {
        switch (service)
        {
            case "Backend":
                return lifetime.ApplicationStarted.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested
                    ? (ServiceCondition.HEALTHY, "Backend host is running.")
                    : (ServiceCondition.DEGRADED, "Backend host is starting or stopping.");
            case "AI":
                using (var client = clients.CreateClient("service-health-ai"))
                using (var response = await client.GetAsync("health", ct))
                {
                    if (!response.IsSuccessStatusCode)
                        return (ServiceCondition.UNAVAILABLE, $"AI health returned HTTP {(int)response.StatusCode}.");
                    var payload = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                    return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("status", out var state)
                        && state.ValueKind == JsonValueKind.String && state.GetString() == "ready"
                        ? (ServiceCondition.HEALTHY, "AI reported ready.")
                        : (ServiceCondition.DEGRADED, "AI responded without confirming readiness.");
                }
            case "Database":
                await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
                return (ServiceCondition.HEALTHY, "SQL query succeeded.");
            case "Cache":
                if (cache is null) return (ServiceCondition.UNKNOWN, "Redis is not configured.");
                await cache.GetAsync("service-health:probe", ct);
                return (ServiceCondition.HEALTHY, "Redis read succeeded.");
            case "Notifications":
                if (!firebase.Value.Enabled || !delivery.Value.Enabled)
                    return (ServiceCondition.UNKNOWN, "Push provider or delivery worker is disabled.");
                if (!push.Configured) return (ServiceCondition.UNAVAILABLE, "Push provider could not initialize.");
                await push.ValidateDelivery(ct);
                return (ServiceCondition.HEALTHY, "Push provider accepted a dry-run request.");
            default: throw new ArgumentOutOfRangeException(nameof(service));
        }
    }
}
