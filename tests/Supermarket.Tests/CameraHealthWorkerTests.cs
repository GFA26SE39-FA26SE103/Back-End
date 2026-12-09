using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure;
using Xunit;

namespace Supermarket.Tests;

public sealed class CameraHealthWorkerTests
{
    [Fact]
    public void DefaultsUseFiveSecondsAndSixteenConcurrentChecks()
    {
        var options = new HealthWorkerOptions();
        Assert.Equal(5, options.IntervalSeconds);
        Assert.Equal(16, options.MaxConcurrentChecks);
        Assert.Equal(3, options.BadObservationsToOpen);
        Assert.Equal(2, options.GoodObservationsToResolve);
    }

    [Fact]
    public async Task IterationProbesOnlyActiveCamerasWithEnabledConnections()
    {
        var store = new CameraHealthTests.MemoryStore();
        var stream = new RecordingStream();
        Guid AddCamera(string status, bool enabled)
        {
            var id = Guid.NewGuid();
            store.Values.Add(new Camera { CameraId = id, Status = status });
            store.Values.Add(new CameraConnection { ConnectionId = Guid.NewGuid(), CameraId = id,
                SourceType = "LIVE", Protocol = "HTTP", StreamUri = "http://camera.example/video", IsEnabled = enabled });
            return id;
        }
        var active = AddCamera("ACTIVE", true);
        AddCamera("INACTIVE", true);
        AddCamera("ACTIVE", false);
        var clock = new CameraHealthTests.TestClock();
        var services = new ServiceCollection();
        services.AddSingleton<ISetupStore>(store);
        services.AddScoped(_ => new CameraHealth(store, new Admin(), stream, clock,
            new CameraHealthRuntimeState(), new TaskNotifier(store, clock)));
        using var provider = services.BuildServiceProvider();
        using var worker = new CameraHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new HealthWorkerOptions()), NullLogger<CameraHealthWorker>.Instance);
        var iteration = typeof(CameraHealthWorker).GetMethod("RunIteration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)iteration.Invoke(worker, [CancellationToken.None])!;
        Assert.Equal(new[] { active }, stream.Probed.ToArray());
    }

    private sealed class Admin : ICurrentUser
    {
        public Guid UserId => Guid.Empty;
        public string Role => "ADMIN";
    }
    private sealed class RecordingStream : ICameraStream
    {
        public ConcurrentQueue<Guid> Probed { get; } = new();
        public Task<ProbeResult> Test(CameraConnection connection, CancellationToken ct)
        {
            Probed.Enqueue(connection.CameraId);
            return Task.FromResult(new ProbeResult(true, "FRAME_RECEIVED", true, []));
        }
        public Task<PreviewFrame> Preview(CameraConnection connection, CancellationToken ct) => throw new NotSupportedException();
    }
}
