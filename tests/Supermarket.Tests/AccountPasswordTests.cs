using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class AccountPasswordTests
{
    [Theory]
    [InlineData(0, false, 400)]
    [InlineData(7, true, 400)]
    [InlineData(8, true, 201)]
    [InlineData(11, true, 201)]
    [InlineData(12, true, 201)]
    [InlineData(128, true, 201)]
    [InlineData(129, true, 400)]
    [InlineData(8, false, 422)]
    public async Task CreateAccountEnforcesPasswordPolicyThroughTheHttpEndpoint(int length, bool special, int status)
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var role = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        store.Values.Add(role);
        var password = special ? new string('a', length - 1) + "!" : new string('a', length);
        await using var factory = new SetupOverviewTests.Factory(store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");

        var response = await client.PostAsJsonAsync("/api/users",
            new CreateUserRequest("new@example.test", password, "New operator", role.RoleId));
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (status == 201)
        {
            var account = Assert.Single(store.Values.OfType<UserAccount>());
            Assert.True(factory.Services.GetRequiredService<IPasswordService>().Verify(account.PasswordHash, password));
            using var json = JsonDocument.Parse(body);
            Assert.False(json.RootElement.TryGetProperty("password", out _));
            Assert.False(json.RootElement.TryGetProperty("passwordHash", out _));
        }
        else
        {
            Assert.Empty(store.Values.OfType<UserAccount>());
            if (length > 128) Assert.Contains("Password is too long. Please use a shorter password.", body);
            else if (status == 400)
            {
                using var json = JsonDocument.Parse(body);
                var errors = json.RootElement.GetProperty("errors").GetProperty("Password");
                Assert.All(errors.EnumerateArray(), error => Assert.Equal(Rules.PasswordRequirement, error.GetString()));
            }
            else
            {
                using var json = JsonDocument.Parse(body);
                Assert.Equal("INVALID_PASSWORD", json.RootElement.GetProperty("code").GetString());
                Assert.Equal(Rules.PasswordRequirement, json.RootElement.GetProperty("detail").GetString());
            }
            Assert.DoesNotContain("string or array type", body);
        }
    }

    [Fact]
    public async Task WhitespaceDoesNotCountAsASpecialCharacter()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        await using var factory = new SetupOverviewTests.Factory(store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");
        var response = await client.PostAsJsonAsync("/api/users",
            new CreateUserRequest("new@example.test", "abcdefg ", "New operator", Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("INVALID_PASSWORD", json.RootElement.GetProperty("code").GetString());
        Assert.Equal(Rules.PasswordRequirement, json.RootElement.GetProperty("detail").GetString());
        Assert.Empty(store.Values.OfType<UserAccount>());
    }
}
