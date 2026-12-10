using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MimeKit;
using Supermarket.Application;

namespace Supermarket.Infrastructure.PasswordRecovery;

public sealed class GmailOAuthOptions
{
    public string Username { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string SenderName { get; set; } = "Supermarket Ops";
    public int TimeoutSeconds { get; set; } = 20;
    public bool IsValid() => MailboxAddress.TryParse(Username, out var parsed) && parsed.Address == Username
        && !Username.Contains('\r') && !Username.Contains('\n')
        && Credential(ClientId) && ClientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal)
        && Credential(ClientSecret) && Credential(RefreshToken) && SenderName.Length is > 0 and <= 100
        && !SenderName.Contains('\r') && !SenderName.Contains('\n') && TimeoutSeconds is >= 5 and <= 60;
    private static bool Credential(string value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsWhiteSpace);
}

public sealed class GmailRecoveryMail(GmailOAuthOptions options, IGmailOAuthTokens tokens, HttpClient client) : IPasswordRecoveryMail
{
    public Task SendReset(string email, string link, int lifetimeMinutes, CancellationToken ct)
        => Send(email, "Reset your Supermarket Ops password",
            $"A password reset was requested for your Supermarket Ops account.\n\nOpen this link to choose a new password:\n{link}\n\nThis link expires in {lifetimeMinutes} minutes and can be used only once. If you did not request it, ignore this email.",
            $"<p>A password reset was requested for your Supermarket Ops account.</p><p><a href=\"{WebUtility.HtmlEncode(link)}\">Reset your password</a></p><p>This link expires in {lifetimeMinutes} minutes and can be used only once.</p><p>If you did not request it, ignore this email.</p>", ct);

    public Task SendPasswordChanged(string email, CancellationToken ct)
        => Send(email, "Your Supermarket Ops password was changed",
            "Your Supermarket Ops password was changed. Existing sessions and reset links are no longer valid. If you did not make this change, contact your administrator immediately.",
            "<p>Your Supermarket Ops password was changed.</p><p>Existing sessions and reset links are no longer valid.</p><p>If you did not make this change, contact your administrator immediately.</p>", ct);

    private async Task Send(string recipient, string subject, string text, string html, CancellationToken ct)
    {
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress(options.SenderName, options.Username));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = subject;
        message.Body = new BodyBuilder { TextBody = text, HtmlBody = html }.ToMessageBody();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var accessToken = await tokens.Get(deadline.Token);
        using var mime = new MemoryStream();
        await message.WriteToAsync(mime, deadline.Token);
        var raw = Convert.ToBase64String(mime.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://gmail.googleapis.com/gmail/v1/users/me/messages/send");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new { raw });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        // Never retry a send automatically: after a timeout it may already have reached Gmail.
        // Do not retain Google's response body (which may contain mailbox or credential details).
        if (!response.IsSuccessStatusCode) throw new GmailDeliveryException($"Gmail send failed (HTTP {(int)response.StatusCode}).");
    }
}

public sealed class GmailDeliveryException(string message) : Exception(message);
