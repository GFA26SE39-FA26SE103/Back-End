using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;

namespace Supermarket.Infrastructure.PasswordRecovery;

public interface IGmailOAuthTokens
{
    Task<string> Get(CancellationToken ct);
}

// One sender credential per process. Google's library handles expiry and refresh; no token file is written.
public sealed class GmailOAuthTokens : IGmailOAuthTokens, IDisposable
{
    public const string SendScope = "https://www.googleapis.com/auth/gmail.send";
    private readonly GoogleAuthorizationCodeFlow flow;
    private readonly UserCredential credential;
    private readonly SemaphoreSlim gate = new(1, 1);

    public GmailOAuthTokens(GmailOAuthOptions options, Google.Apis.Http.IHttpClientFactory? factory = null,
        Google.Apis.Util.IClock? clock = null)
    {
        var initializer = new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets { ClientId = options.ClientId, ClientSecret = options.ClientSecret },
            Scopes = new[] { SendScope }
        };
        if (factory is not null) initializer.HttpClientFactory = factory;
        if (clock is not null) initializer.Clock = clock;
        flow = new(initializer);
        credential = new(flow, options.Username, new TokenResponse { RefreshToken = options.RefreshToken });
    }

    public async Task<string> Get(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var token = await credential.GetAccessTokenForRequestAsync(cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(token)) throw new GmailDeliveryException("Google returned no OAuth access token.");
            return token;
        }
        catch (TokenResponseException)
        {
            // Do not propagate Google's raw error description or an inner exception containing secrets.
            throw new GmailDeliveryException("Gmail OAuth authorization failed; check the sender's grant and server configuration.");
        }
        finally { gate.Release(); }
    }

    public void Dispose() { flow.Dispose(); gate.Dispose(); }
}
