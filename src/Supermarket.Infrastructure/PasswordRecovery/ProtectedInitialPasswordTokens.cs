using Microsoft.AspNetCore.DataProtection;
using Supermarket.Application;

namespace Supermarket.Infrastructure.PasswordRecovery;

public sealed class ProtectedInitialPasswordTokens(IDataProtectionProvider provider) : IInitialPasswordTokens
{
    private readonly ProtectedResetTokens tokens = new(provider.CreateProtector("FA26SE103.InitialPassword.v1"));
    public string Create(PasswordResetTicket ticket) => tokens.Create(ticket);
    public PasswordResetTicket? Read(string token) => tokens.Read(token);
}
