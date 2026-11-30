using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class CameraConnectionTests
{
    [Fact]
    public async Task SourceTestAndLivePlaybackWorkWhenAiHealthAnalysisIsUnavailable()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var camera = new Camera { CameraId = Guid.NewGuid(), Status = "ACTIVE" };
        var connection = new CameraConnection
        {
            ConnectionId = Guid.NewGuid(), CameraId = camera.CameraId, SourceType = "LIVE", Protocol = "RTSP",
            StreamUri = "rtsp://camera.example.test/live"
        };
        store.Values.AddRange([camera, connection]);
        var stream = new SourceOnlyStream();
        await using var root = new SetupOverviewTests.Factory(store);
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICameraStream>();
            services.AddSingleton<ICameraStream>(stream);
            services.RemoveAll<IMediaGateway>();
            services.AddSingleton<IMediaGateway>(new Gateway());
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");
        var route = $"/api/cameras/{camera.CameraId}";

        using var test = await client.PostAsync(route + "/connection/test", null);
        test.EnsureSuccessStatusCode();
        var tested = await test.Content.ReadFromJsonAsync<ConnectionView>();
        Assert.Equal("SUCCESS", tested!.LastTestResult);
        Assert.Equal("FRAME_RECEIVED", tested.LastTestMessage);
        Assert.Equal(1, stream.ConnectionCalls);

        using var enable = await client.PostAsync(route + "/connection/enable", null);
        enable.EnsureSuccessStatusCode();
        using var playback = await client.PostAsync(route + "/playback", null);
        playback.EnsureSuccessStatusCode();
        var view = await playback.Content.ReadFromJsonAsync<CameraPlaybackView>();
        Assert.Equal("WEBRTC", view!.Transport);
        Assert.Equal("https://stream.example.test/live/whep", view.Url);
        Assert.Equal(0, stream.HealthCalls);
    }

    private sealed class SourceOnlyStream : ICameraStream
    {
        public int ConnectionCalls { get; private set; }
        public int HealthCalls { get; private set; }

        public Task<ProbeResult> TestConnection(CameraConnection connection, CancellationToken ct)
        {
            ConnectionCalls++;
            return Task.FromResult(new ProbeResult(true, "FRAME_RECEIVED"));
        }

        public Task<ProbeResult> Test(CameraConnection connection, CancellationToken ct)
        {
            HealthCalls++;
            throw new InvalidOperationException("AI health analysis is unavailable.");
        }

        public Task<PreviewFrame> Preview(CameraConnection connection, CancellationToken ct) =>
            Task.FromResult(new PreviewFrame([0xFF, 0xD8, 0xFF, 0xD9], "image/jpeg"));
    }

    private sealed class Gateway : IMediaGateway
    {
        public Task<PlaybackEndpoint> EnsurePlayback(CameraConnection connection, CancellationToken ct) =>
            Task.FromResult(new PlaybackEndpoint("WEBRTC", "https://stream.example.test/live/whep"));
    }
}
