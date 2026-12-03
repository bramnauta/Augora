using System.Text.Encodings.Web;
using Augora.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Augora.Server.Auth;

internal sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiTokenService tokens,
    SignInManager<AppUser> signInManager)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiToken";

    /// <summary>Claim on the principal of a token that may act on behalf of others.</summary>
    public const string OnBehalfClaim = "augora:on_behalf";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var secret = AuthSetup.GetBearerToken(Context);
        if (!ApiTokenService.LooksLikeApiToken(secret))
        {
            return AuthenticateResult.NoResult();
        }

        var token = await tokens.ValidateAsync(secret!, Context.RequestAborted);
        if (token?.User is not { } user)
        {
            return AuthenticateResult.Fail("Invalid API token.");
        }

        var principal = await signInManager.CreateUserPrincipalAsync(user);
        if (token.CanActOnBehalf)
        {
            ((System.Security.Claims.ClaimsIdentity)principal.Identity!).AddClaim(new System.Security.Claims.Claim(OnBehalfClaim, token.Name));
        }

        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
}
