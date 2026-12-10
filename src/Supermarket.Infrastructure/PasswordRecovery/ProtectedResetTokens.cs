using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Supermarket.Application;

namespace Supermarket.Infrastructure.PasswordRecovery;

public sealed class ProtectedResetTokens(IDataProtectionProvider provider) : IPasswordResetTokens
{
    private readonly IDataProtector protector = provider.CreateProtector("FA26SE103.PasswordRecovery.v1");
    public string Create(PasswordResetTicket ticket)
        => protector.Protect(JsonSerializer.Serialize(new Envelope(ticket, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))));
    public PasswordResetTicket? Read(string token)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) return null;
            var envelope = JsonSerializer.Deserialize<Envelope>(protector.Unprotect(token));
            return envelope is { Nonce.Length: 64, Ticket.CredentialStamp.Length: 64 }
                && envelope.Ticket.UserId != Guid.Empty && !string.IsNullOrWhiteSpace(envelope.Ticket.Email)
                ? envelope.Ticket : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException or ArgumentException) { return null; }
    }
    private sealed record Envelope(PasswordResetTicket Ticket, string Nonce);
}
