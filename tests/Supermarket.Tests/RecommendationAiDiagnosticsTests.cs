using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Infrastructure.Ai;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class RecommendationAiDiagnosticsTests
{
    private const string Secret = "private-key-or-provider-payload-never-log";
    private static readonly HistoricalRecommendationSignal[] Signals =
        [new(0, "EVENTS", "CONGESTION", "INSPECT_HISTORICAL_CONGESTION", null, 8, 1, 7)];

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task HttpFailuresLogStatusAndRequestIdWithoutProviderBodyOrCredentials(int status)
    {
        var log = new CaptureLog();
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(Secret), Headers = { { "x-request-id", "req_test-http" } }
        }));
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log).DraftHistorical(Signals, default));
        Assert.Equal("RECOMMENDATION_AI_UNAVAILABLE", error.Code);
        var entry = Warning(log, 6102, "HttpError");
        Assert.Equal(status, entry.Fields["HttpStatusCode"]);
        Assert.Equal("req_test-http", entry.Fields["ProviderRequestId"]);
        Assert.Equal("historical_operational_recommendations", entry.Fields["RequestKind"]);
        Assert.Equal("test-model", entry.Fields["Model"]);
        Assert.Equal(60, entry.Fields["TimeoutSeconds"]);
        Assert.IsType<long>(entry.Fields["ElapsedMilliseconds"]);
        AssertSafe(log, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheConfiguredDeadlineCoversHeadersAndResponseBody(bool delayBody)
    {
        var log = new CaptureLog();
        using var http = Client(async (_, ct) =>
        {
            if (!delayBody) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new(HttpStatusCode.OK)
            {
                Content = new StreamingContent((_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token)),
                Headers = { { "x-request-id", "req_delayed-body" } }
            };
        });
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log, 1).DraftHistorical(Signals, default));
        Assert.Equal("RECOMMENDATION_AI_UNAVAILABLE", error.Code);
        var entry = Warning(log, 6101, "Timeout");
        Assert.Equal(1, entry.Fields["TimeoutSeconds"]);
        Assert.Equal(delayBody ? "ReadResponse" : "SendRequest", entry.Fields["Phase"]);
        Assert.Equal(delayBody ? 200 : null, (int?)entry.Fields["HttpStatusCode"]);
        AssertSafe(log, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationPropagatesWithoutBeingLoggedAsProviderFailure(bool duringBody)
    {
        var log = new CaptureLog();
        using var cancelled = new CancellationTokenSource();
        using var http = Client((_, ct) =>
        {
            if (!duringBody)
            {
                cancelled.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamingContent((_, token) =>
                {
                    cancelled.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                })
            });
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Model(http, log).DraftHistorical(Signals, cancelled.Token));
        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Equal(6105, Assert.Single(log.Entries).Event.Id);
        AssertSafe(log);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("body")]
    [InlineData("transport-cancellation")]
    public async Task TransportFailuresLogTheirPhaseWithoutExceptionMessages(string failure)
    {
        var log = new CaptureLog();
        using var http = Client((_, _) => failure switch
        {
            "transport" => throw new HttpRequestException(Secret),
            "transport-cancellation" => throw new OperationCanceledException(Secret),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamingContent((_, _) => throw new IOException(Secret)) })
        });
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log).DraftHistorical(Signals, default));
        Assert.Equal("RECOMMENDATION_AI_UNAVAILABLE", error.Code);
        var expected = failure switch { "transport" => "TransportError", "body" => "ResponseReadError", _ => "TransportCancellation" };
        Warning(log, 6103, expected);
        AssertSafe(log, error);
    }

    [Theory]
    [InlineData("incomplete", "max_output_tokens")]
    [InlineData("incomplete", "content_filter")]
    [InlineData("failed", "other")]
    public async Task UnfinishedResponsesLogOnlyRecognizedStatusAndIncompleteReason(string status, string reason)
    {
        var log = new CaptureLog();
        using var http = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { status, incomplete_details = new { reason = reason == "other" ? Secret : reason }, error = Secret })
        }));
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log).DraftHistorical(Signals, default));
        Assert.Equal("RECOMMENDATION_AI_INVALID_RESPONSE", error.Code);
        var entry = Warning(log, 6104, "ResponseNotCompleted");
        Assert.Equal(status, entry.Fields["ResponseStatus"]);
        Assert.Equal(reason, entry.Fields["IncompleteReason"]);
        AssertSafe(log, error);
    }

    [Theory]
    [InlineData("malformed-envelope", "MalformedJson")]
    [InlineData("missing-status", "InvalidEnvelope")]
    [InlineData("missing-text", "MissingOutput")]
    [InlineData("refusal", "Refused")]
    [InlineData("malformed-text", "MalformedJson")]
    [InlineData("wrong-schema", "InvalidDraftSchema")]
    [InlineData("unknown-index", "InvalidDraftValues")]
    [InlineData("duplicate-index", "InvalidDraftValues")]
    [InlineData("long-title", "InvalidDraftValues")]
    [InlineData("long-description", "InvalidDraftValues")]
    public async Task InvalidOutputLogsItsReasonWithoutLoggingGeneratedText(string scenario, string expected)
    {
        var log = new CaptureLog();
        object Draft(int index = 0, string? title = null, string? description = null) =>
            new { candidateIndex = index, title = title ?? Secret, description = description ?? Secret };
        var text = System.Text.Json.JsonSerializer.Serialize(new
        {
            recommendations = scenario switch
            {
                "unknown-index" => new[] { Draft(8) },
                "duplicate-index" => new[] { Draft(), Draft() },
                "long-title" => new[] { Draft(title: new string('x', 121) + Secret) },
                "long-description" => new[] { Draft(description: new string('x', 601) + Secret) },
                _ => new[] { Draft() }
            }
        });
        using var http = Client((_, _) => Task.FromResult(scenario switch
        {
            "malformed-envelope" => new(HttpStatusCode.OK) { Content = new StringContent("{" + Secret) },
            "missing-status" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { error = Secret }) },
            "missing-text" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { status = "completed", output = Array.Empty<object>() }) },
            "refusal" => Envelope("refusal", Secret),
            "malformed-text" => Envelope("output_text", "{" + Secret),
            "wrong-schema" => Envelope("output_text", "{\"extra\":\"" + Secret + "\"}"),
            _ => Envelope("output_text", text)
        }));
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log).DraftHistorical(Signals, default));
        Assert.Equal("RECOMMENDATION_AI_INVALID_RESPONSE", error.Code);
        Warning(log, 6104, expected);
        AssertSafe(log, error);
    }

    [Fact]
    public async Task MissingConfigurationFailsWithoutSendingARequestOrLoggingCredentials()
    {
        var log = new CaptureLog(); var sent = false;
        using var http = Client((_, _) => { sent = true; throw new InvalidOperationException(); });
        var model = new OpenAiRecommendationModel(http, Options.Create(new RecommendationAiOptions { ApiKey = Secret }), log);
        var error = await Assert.ThrowsAsync<AppError>(() => model.DraftHistorical(Signals, default));
        Assert.False(sent);
        Assert.Equal("RECOMMENDATION_AI_NOT_CONFIGURED", error.Code);
        Warning(log, 6100, "NotConfigured");
        AssertSafe(log, error);
    }

    [Fact]
    public async Task ValidAdviceIsReturnedWithoutFailureLogs()
    {
        var log = new CaptureLog();
        using var http = Client((_, _) => Task.FromResult(Envelope("output_text",
            """{"recommendations":[{"candidateIndex":0,"title":"Review congestion","description":"Inspect the aisle for obstacles."}]}""")));
        var result = await Model(http, log).DraftHistorical(Signals, default);
        Assert.Equal("Inspect the aisle for obstacles.", Assert.Single(result.Recommendations).Description);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task UntrustedProviderRequestIdIsOmittedFromLogs()
    {
        var log = new CaptureLog();
        using var http = Client((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
            response.Headers.TryAddWithoutValidation("x-request-id", "req_ " + Secret);
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<AppError>(() => Model(http, log).DraftHistorical(Signals, default));
        Assert.Null(Warning(log, 6102, "HttpError").Fields["ProviderRequestId"]);
        AssertSafe(log, error);
    }

    private static OpenAiRecommendationModel Model(HttpClient http, CaptureLog log, int timeout = 60) => new(http,
        Options.Create(new RecommendationAiOptions { ApiKey = Secret, Model = "test-model", TimeoutSeconds = timeout }), log);

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("https://unit-test.invalid/v1/"), Timeout = Timeout.InfiniteTimeSpan };

    private static HttpResponseMessage Envelope(string type, string text) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { status = "completed", output = new[] { new { type = "message", content = new[] { new { type, text } } } } })
    };

    private static Entry Warning(CaptureLog log, int id, string kind)
    {
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(id, entry.Event.Id);
        Assert.Equal(kind, entry.Fields["FailureKind"]);
        return entry;
    }

    private static void AssertSafe(CaptureLog log, AppError? error = null)
    {
        Assert.All(log.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain(Secret, entry.Message);
            Assert.DoesNotContain(Secret, string.Join(" ", entry.Fields.Values));
        });
        if (error is not null) Assert.DoesNotContain(Secret, error.Message);
    }

    private sealed record Entry(LogLevel Level, EventId Event, string Message, Dictionary<string, object?> Fields, Exception? Exception);
    private sealed class CaptureLog : ILogger<OpenAiRecommendationModel>
    {
        public List<Entry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(new(level, id, formatter(state, exception),
                ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value), exception));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class StreamingContent(Func<Stream, CancellationToken, Task> write) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream, default);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) => write(stream, ct);
    }
}
