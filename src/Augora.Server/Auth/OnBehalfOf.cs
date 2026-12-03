using System.Security.Claims;
using Augora.Contracts;
using Augora.Server.Data;
using Microsoft.AspNetCore.Identity;

namespace Augora.Server.Auth;

/// <summary>
/// Lets an API token that may act on behalf of others (Home Assistant) send a request as another user, with
/// <see cref="ApiTokenHeaders.OnBehalfOf"/>. The request then is that user's in every way: Augora picks their Spotify account, their
/// podcasts and what they may do. Only a token made by an administrator can, and only while its owner is still an administrator.
/// </summary>
internal static partial class OnBehalfOf
{
    /// <summary>Claim on the principal of a request that is made on behalf of someone: the name of the token that made it.</summary>
    public const string ActorClaim = "augora:actor";

    public static IApplicationBuilder UseOnBehalfOf(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (!context.Request.Headers.TryGetValue(ApiTokenHeaders.OnBehalfOf, out var header) || string.IsNullOrWhiteSpace(header)
            || context.User.Identity?.IsAuthenticated != true)
        {
            // Without the header there is nothing to do; without a user the request is refused as usual.
            await next(context);
            return;
        }

        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OnBehalfOf));

        if (context.User.FindFirstValue(ApiTokenAuthenticationHandler.OnBehalfClaim) is not { } tokenName || !context.User.IsInRole(Roles.Admin))
        {
            await Results.Problem(
                    title: "This token may not act on behalf of others.",
                    statusCode: StatusCodes.Status403Forbidden,
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.OnBehalfNotAllowed })
                .ExecuteAsync(context);
            return;
        }

        var userName = Decode(header.ToString());
        var users = context.RequestServices.GetRequiredService<UserManager<AppUser>>();
        if (userName is null || await users.FindByNameAsync(userName) is not { } user)
        {
            await Results.Problem(
                    title: "There is no user with that name.",
                    statusCode: StatusCodes.Status403Forbidden,
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.OnBehalfUnknownUser })
                .ExecuteAsync(context);
            return;
        }

        var principal = await context.RequestServices.GetRequiredService<SignInManager<AppUser>>().CreateUserPrincipalAsync(user);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ActorClaim, tokenName));
        context.User = principal;
        LogActing(logger, tokenName, user.UserName ?? user.Id, context.Request.Method, context.Request.Path);

        await next(context);
    });

    /// <summary>The user name from the header (percent-encoded UTF-8); null when it is empty or not valid.</summary>
    internal static string? Decode(string value)
    {
        try
        {
            var name = Uri.UnescapeDataString(value.Trim());
            return name.Length is > 0 and <= 256 && !name.Any(char.IsControl) ? name : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "API token {Token} acts on behalf of {User}: {Method} {Path}")]
    private static partial void LogActing(ILogger logger, string token, string user, string method, PathString path);
}
