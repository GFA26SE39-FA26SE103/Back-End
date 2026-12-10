using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Supermarket.Application;

namespace Supermarket.Infrastructure.PasswordRecovery;

public sealed class RecoveryMailQueue(IClock clock, PasswordRecoveryOptions options, ILogger<RecoveryMailQueue> logger) : IPasswordRecoveryQueue
{
    private readonly Channel<RecoveryMailJob> channel = Channel.CreateBounded<RecoveryMailJob>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Dictionary<string, DateTime> recent = new();
    private readonly object gate = new();
    public ChannelReader<RecoveryMailJob> Reader => channel.Reader;

    public RecoveryQueueResult Request(string normalizedEmail)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail)));
        lock (gate)
        {
            var now = clock.UtcNow;
            foreach (var expired in recent.Where(x => x.Value <= now).Select(x => x.Key).ToArray()) recent.Remove(expired);
            if (recent.ContainsKey(key)) return RecoveryQueueResult.Cooldown;
            if (recent.Count >= 4096 || !channel.Writer.TryWrite(new(Email: normalizedEmail))) return RecoveryQueueResult.Full;
            recent[key] = now.AddSeconds(options.RequestCooldownSeconds);
            return RecoveryQueueResult.Queued;
        }
    }
    public bool PasswordChanged(Guid userId)
    {
        if (channel.Writer.TryWrite(new(ChangedUserId: userId))) return true;
        logger.LogWarning("Password-change email could not be queued; recovery mail queue is full.");
        return false;
    }
}

public sealed class RecoveryMailWorker(RecoveryMailQueue queue, IServiceScopeFactory scopes, ILogger<RecoveryMailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<Supermarket.Application.PasswordRecovery>().Deliver(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            // SMTP/SQL exception messages may contain addresses, credentials or links. Log only the error type.
            catch (Exception e) { logger.LogWarning("Recovery email delivery failed ({ErrorType}); the user may request another link.", e.GetType().Name); }
        }
    }
}
