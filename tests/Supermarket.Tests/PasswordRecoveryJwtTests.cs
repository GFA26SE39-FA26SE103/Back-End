using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Supermarket.Api;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class PasswordRecoveryJwtTests
{
    private const string SigningKey = "unit-test-signing-key-that-is-only-for-password-recovery-tests";

    [Fact]
    public async Task ActivityRenewsAValidSessionButCannotRenewAnExpiredOrRevokedCredential()
    {
        var w = new PasswordRecoveryTests.World(); w.Clock.UtcNow = DateTime.UtcNow.AddMinutes(-10);
        w.Store.Values.Add(new Role { RoleId = w.Account.RoleId, Name = "ADMIN" });
        await using var factory = Factory(w);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/renew", null)).StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = w.Account.Email, password = "old-password!" });
        var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        w.Clock.UtcNow = DateTime.UtcNow;
        var renewal = await client.PostAsync("/api/auth/renew", null);
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
        Assert.True(renewal.Headers.CacheControl?.NoStore);
        var renewed = (await renewal.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(session.User.UserId, renewed.User.UserId);
        Assert.True(renewed.ExpiresAt > session.ExpiresAt);
        w.Clock.UtcNow = session.ExpiresAt;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/renew", null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        w.Account.Status = "DISABLED";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/renew", null)).StatusCode);
    }

    [Theory, InlineData("ADMIN"), InlineData("OPERATOR"), InlineData("MANAGER"), InlineData("STAFF")]
    public async Task ResetRevokesTheActualBearerTokenAndRequiresTheNewPasswordForEveryRole(string role)
    {
        var w = new PasswordRecoveryTests.World(); w.Clock.UtcNow = DateTime.UtcNow;
        w.Store.Values.Add(new Role { RoleId = w.Account.RoleId, Name = role });
        await using var factory = Factory(w);
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = w.Account.Email, password = "old-password!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        var token = w.Token();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/auth/reset-password", new { token, password = "new-password!", confirmPassword = "new-password!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new { email = w.Account.Email, password = "old-password!" })).StatusCode);
        var next = await client.PostAsJsonAsync("/api/auth/login", new { email = w.Account.Email, password = "new-password!" });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var nextSession = (await next.Content.ReadFromJsonAsync<LoginResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", nextSession.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task EnablingRecoveryRejectsLegacyTokensWithoutCredentialBinding()
    {
        var w = new PasswordRecoveryTests.World(); w.Clock.UtcNow = DateTime.UtcNow;
        w.Store.Values.Add(new Role { RoleId = w.Account.RoleId, Name = "ADMIN" });
        await using var factory = Factory(w); using var client = factory.CreateClient();
        var jwt = new JwtSecurityToken("FA26SE103", "FA26SE103.Client",
            [new Claim(ClaimTypes.NameIdentifier, w.Account.UserId.ToString()), new Claim(ClaimTypes.Role, "ADMIN")],
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Theory, InlineData("PENDING_ACTIVATION"), InlineData("ACTIVE")]
    public async Task PendingOrTemporaryCredentialsCannotUseEvenAnOtherwiseValidBearerToken(string status)
    {
        var w = new PasswordRecoveryTests.World(); w.Clock.UtcNow = DateTime.UtcNow;
        w.Store.Values.Add(new Role { RoleId = w.Account.RoleId, Name = "ADMIN" });
        w.Account.Status = status;
        w.Account.PasswordHash = AccountOnboarding.TemporaryHashPrefix + w.Account.PasswordHash;
        await using var factory = Factory(w); using var client = factory.CreateClient();
        var jwt = new JwtSecurityToken("FA26SE103", "FA26SE103.Client",
            [new Claim(ClaimTypes.NameIdentifier, w.Account.UserId.ToString()), new Claim(ClaimTypes.Role, "ADMIN"),
             new Claim("credential_stamp", PasswordCredentialStamp.FromHash(w.Account.PasswordHash))],
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task AnonymousRequestsAreRateLimitedWithoutChangingTheAccount()
    {
        var w = new PasswordRecoveryTests.World(); await using var factory = Factory(w); using var client = factory.CreateClient();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = "missing@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = w.Account.Email })).StatusCode);
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
        Assert.Empty(w.Mail.Resets);
    }

    private static WebApplicationFactory<Program> Factory(PasswordRecoveryTests.World w)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SqlServer"] = "Server=127.0.0.1,1;Database=unused;User Id=unused;Password=unused;Connect Timeout=1;TrustServerCertificate=True",
                ["Jwt:Key"] = SigningKey, ["Bootstrap:Enabled"] = "false", ["FloorPlan:Provider"] = "Local",
                ["CameraHealth:Enabled"] = "false", ["Monitoring:Enabled"] = "false", ["Notifications:Push:Enabled"] = "false",
                ["TaskOffers:Enabled"] = "false", ["SlaMonitor:Enabled"] = "false", ["ShiftSwaps:Enabled"] = "false",
                ["PasswordRecovery:Enabled"] = "false"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<PasswordRecoveryOptions>(o => o.Enabled = true);
                services.PostConfigure<JwtOptions>(o => o.Key = SigningKey);
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                    o.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)));
                services.RemoveAll<ISetupStore>(); services.AddSingleton<ISetupStore>(w.Store);
                services.RemoveAll<IAtomicPasswordResetStore>(); services.AddSingleton<IAtomicPasswordResetStore>(w.Writer);
                services.RemoveAll<IPasswordResetTokens>(); services.AddSingleton<IPasswordResetTokens>(w.Tokens);
                services.RemoveAll<IPasswordRecoveryQueue>(); services.AddSingleton<IPasswordRecoveryQueue>(w.Queue);
                services.RemoveAll<IPasswordRecoveryMail>(); services.AddSingleton<IPasswordRecoveryMail>(w.Mail);
                services.RemoveAll<IClock>(); services.AddSingleton<IClock>(w.Clock);
            });
        });
}
