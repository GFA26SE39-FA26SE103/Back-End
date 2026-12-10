using System.Net;
using System.Text;
using System.Text.Json;
using Google.Apis.Http;
using MimeKit;
using Supermarket.Infrastructure.PasswordRecovery;
using Xunit;

namespace Supermarket.Tests;

public sealed class GmailOAuthTests
{
    private static GmailOAuthOptions Options() => new()
    {
        Username = "sender@gmail.com", ClientId = "test-client.apps.googleusercontent.com",
        ClientSecret = "test-client-secret", RefreshToken = "test-refresh-token"
    };

    [Theory]
    [InlineData("valid", true)]
    [InlineData("mailbox", false)]
    [InlineData("client", false)]
    [InlineData("secret", false)]
    [InlineData("refresh", false)]
    [InlineData("whitespace", false)]
    [InlineData("header", false)]
    [InlineData("timeout", false)]
    public void SenderConfigurationRequiresAnOfflineOAuthGrant(string change, bool valid)
    {
        var options = Options();
        switch (change)
        {
            case "mailbox": options.Username = "not-email"; break;
            case "client": options.ClientId = ""; break;
            case "secret": options.ClientSecret = ""; break;
            case "refresh": options.RefreshToken = ""; break;
            case "whitespace": options.RefreshToken += "\n"; break;
            case "header": options.SenderName += "\r\nBcc:other@example.test"; break;
            case "timeout": options.TimeoutSeconds = 0; break;
        }
        Assert.Equal(valid, options.IsValid());
    }

    [Fact]
    public async Task GoogleLibraryRefreshesOfflineGrantCachesAndRefreshesBeforeExpiry()
    {
        var calls = 0;
        var clock = new Clock();
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.AbsoluteUri);
            var form = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("grant_type=refresh_token", form);
            Assert.Contains("refresh_token=test-refresh-token", form);
            Assert.Contains("client_id=test-client.apps.googleusercontent.com", form);
            Assert.Contains("client_secret=test-client-secret", form);
            return Json(HttpStatusCode.OK, $$"""{"access_token":"access-{{Interlocked.Increment(ref calls)}}","expires_in":3600,"token_type":"Bearer"}""");
        });
        using var tokens = new GmailOAuthTokens(Options(), new Factory(handler), clock);
        Assert.Equal("access-1", await tokens.Get(default));
        Assert.Equal("access-1", await tokens.Get(default));
        Assert.Equal(1, calls);
        clock.UtcNow = clock.UtcNow.AddHours(2);
        Assert.Equal("access-2", await tokens.Get(default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ConcurrentMailJobsShareOneTokenRefresh()
    {
        var calls = 0;
        var handler = new Handler(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(20, ct);
            return Json(HttpStatusCode.OK, """{"access_token":"one-access","expires_in":3600,"token_type":"Bearer"}""");
        });
        using var tokens = new GmailOAuthTokens(Options(), new Factory(handler));
        var result = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => tokens.Get(default)));
        Assert.All(result, token => Assert.Equal("one-access", token));
        Assert.Equal(1, calls);
    }

    [Theory, InlineData(400), InlineData(401)]
    public async Task RevokedGrantFailsWithoutExposingGooglesResponse(int status)
    {
        using var tokens = new GmailOAuthTokens(Options(), new Factory(new Handler((_, _) => Task.FromResult(
            Json((HttpStatusCode)status, """{"error":"invalid_grant","error_description":"PRIVATE test-refresh-token sender@gmail.com"}""")))));
        var error = await Assert.ThrowsAsync<GmailDeliveryException>(() => tokens.Get(default));
        Assert.DoesNotContain("PRIVATE", error.ToString());
        Assert.DoesNotContain("test-refresh-token", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task CancelledTokenRequestDoesNotContactGoogle()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var tokens = new GmailOAuthTokens(Options(), new Factory(new Handler((_, _) => throw new InvalidOperationException("must not send"))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens.Get(cancelled.Token));
    }

    [Theory]
    [InlineData("ADMIN", "Administrator")]
    [InlineData("MANAGER", "Manager")]
    [InlineData("OPERATOR", "Operator")]
    [InlineData("STAFF", "Staff")]
    public async Task InvitationExplainsOnlyTheRecipientsPlatformInBothMailFormats(string role, string label)
    {
        var calls = 0;
        const string loginUrl = "https://example.test/login";
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            calls++;
            Assert.Equal("test-access", request.Headers.Authorization!.Parameter);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var raw = json.RootElement.GetProperty("raw").GetString()!.Replace('-', '+').Replace('_', '/');
            raw = raw.PadRight((raw.Length + 3) / 4 * 4, '=');
            using var bytes = new MemoryStream(Convert.FromBase64String(raw));
            using var message = await MimeMessage.LoadAsync(bytes, ct);
            Assert.Contains("&lt;Recipient&gt;", message.HtmlBody);
            foreach (var body in new[] { message.TextBody, message.HtmlBody })
            {
                Assert.Contains($"Role: {label}", body);
                Assert.Contains("24 hours", body);
                if (role == "STAFF")
                {
                    Assert.Contains("Android app on your phone", body);
                    Assert.DoesNotContain(loginUrl, body);
                    Assert.DoesNotContain("website", body);
                }
                else
                {
                    Assert.Contains("Supermarket Ops website", body);
                    Assert.Contains(loginUrl, body);
                    Assert.DoesNotContain("Android", body);
                }
            }
            return Json(HttpStatusCode.OK, """{"id":"sent-message"}""");
        }));
        var sender = new GmailRecoveryMail(Options(), new Tokens(), http);
        await sender.Send("recipient@example.test", "<Recipient>", "temporary-password!", loginUrl, role, default);
        Assert.Equal(1, calls);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task SendsOAuthAuthorizedMimeForResetAndChangedNotice(bool changed)
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-access", request.Headers.Authorization.Parameter);
            var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var raw = json.RootElement.GetProperty("raw").GetString()!;
            Assert.DoesNotContain("=", raw);
            raw = raw.Replace('-', '+').Replace('_', '/');
            raw = raw.PadRight((raw.Length + 3) / 4 * 4, '=');
            using var bytes = new MemoryStream(Convert.FromBase64String(raw));
            using var message = await MimeMessage.LoadAsync(bytes, ct);
            Assert.Equal("sender@gmail.com", message.From.Mailboxes.Single().Address);
            Assert.Equal("recipient@example.test", message.To.Mailboxes.Single().Address);
            if (changed)
            {
                Assert.Contains("was changed", message.Subject);
                Assert.DoesNotContain("#token=", message.TextBody);
            }
            else
            {
                Assert.Contains("#token=private-reset-token", message.TextBody);
                Assert.Contains("expires in 15 minutes", message.TextBody);
                Assert.Contains("&amp;", message.HtmlBody);
            }
            return Json(HttpStatusCode.OK, """{"id":"sent-message"}""");
        }));
        var sender = new GmailRecoveryMail(Options(), new Tokens(), http);
        if (changed) await sender.SendPasswordChanged("recipient@example.test", default);
        else await sender.SendReset("recipient@example.test", "https://example.test/reset-password#token=private-reset-token&extra=1", 15, default);
        Assert.Equal(1, calls);
    }

    [Theory, InlineData(401), InlineData(403), InlineData(429), InlineData(500), InlineData(302)]
    public async Task GmailFailureIsNotReportedAsSuccessOrRetried(int status)
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Json((HttpStatusCode)status, "PRIVATE mailbox contents"));
        }));
        var sender = new GmailRecoveryMail(Options(), new Tokens(), http);
        var error = await Assert.ThrowsAsync<GmailDeliveryException>(() => sender.SendPasswordChanged("recipient@example.test", default));
        Assert.DoesNotContain("PRIVATE", error.ToString());
        Assert.Equal(1, calls);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Tokens : IGmailOAuthTokens
    {
        public Task<string> Get(CancellationToken ct) => Task.FromResult("test-access");
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
    private sealed class Factory(HttpMessageHandler handler) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }
    private sealed class Clock : Google.Apis.Util.IClock
    {
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;
        [Obsolete("Use UTC")]
        public DateTime Now => UtcNow.ToLocalTime();
    }
}
