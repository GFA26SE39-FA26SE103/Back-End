using System.Net;
using MailKit.Security;
using MimeKit;
using Supermarket.Application;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace Supermarket.Infrastructure.PasswordRecovery;

public sealed class GmailSmtpOptions
{
    public string Username { get; set; } = "";
    public string AppPassword { get; set; } = "";
    public string SenderName { get; set; } = "Supermarket Ops";
    public int TimeoutSeconds { get; set; } = 20;
    public bool IsValid() => MailboxAddress.TryParse(Username, out var parsed) && parsed.Address == Username
        && !Username.Contains('\r') && !Username.Contains('\n')
        && AppPassword.Replace(" ", "").Length == 16 && SenderName.Length is > 0 and <= 100
        && !SenderName.Contains('\r') && !SenderName.Contains('\n') && TimeoutSeconds is >= 5 and <= 60;
}

public sealed class GmailRecoveryMail(GmailSmtpOptions options) : IPasswordRecoveryMail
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
        using var client = new SmtpClient { Timeout = options.TimeoutSeconds * 1000, CheckCertificateRevocation = true };
        await client.ConnectAsync("smtp.gmail.com", 587, SecureSocketOptions.StartTls, deadline.Token);
        await client.AuthenticateAsync(options.Username, options.AppPassword.Replace(" ", ""), deadline.Token);
        await client.SendAsync(new MailKit.Net.Smtp.SmtpSendRequest(message), deadline.Token);
        await client.DisconnectAsync(true, deadline.Token);
    }
}
