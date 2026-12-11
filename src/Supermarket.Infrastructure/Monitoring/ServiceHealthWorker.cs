using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Supermarket.Application;

namespace Supermarket.Infrastructure.Monitoring;

public sealed class ServiceHealthWorker(IServiceScopeFactory scopes, ServiceHealthOptions options, ILogger<ServiceHealthWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.IntervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var reference = Guid.NewGuid().ToString("N");
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ServiceHealth>().Check(reference, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError("Scheduled service check failed ({ErrorType}), reference {Reference}", ex.GetType().Name, reference); }
        }
    }
}
