using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolManagementBe.Auth;

/// <summary>
/// RA-751 / ADR-0010: authorization for read-only callers (the Admin UI).
///
/// Every endpoint that calls <c>RequireAuthorization()</c> with no policy uses
/// the default policy, which <see cref="AddCallerAccessPolicies"/> sets to
/// "authenticated AND not a read-only caller". So a read-only caller is
/// refused (403) everywhere by default, including every write route, and a
/// new endpoint stays closed to it unless it opts in.
///
/// An endpoint opts in with <c>RequireAuthorization(CallerAccessPolicies.ReadOnlyCallerAllowed)</c>.
/// That policy lets every other caller through unchanged and lets a read-only
/// caller through only for GET or HEAD.
///
/// RA-600 / ADR-0006: an endpoint only the operator backend may call uses
/// <c>RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly)</c>, which
/// also refuses every other full-access caller (management-fe included).
/// </summary>
public static class CallerAccessPolicies
{
    /// <summary>
    /// Policy for read endpoints the Admin UI may call. Full-access callers
    /// pass as they would the default policy; a read-only caller passes only
    /// for GET or HEAD.
    /// </summary>
    public const string ReadOnlyCallerAllowed = "ReadOnlyCallerAllowed";

    /// <summary>
    /// RA-600: policy for endpoints only the operator backend may call, such as
    /// recording a GOV.UK Pay card payment. Passes only a caller whose clientId is in
    /// <see cref="ClientIdAuthenticationOptions.OperatorBackendClientIds"/>.
    /// </summary>
    public const string OperatorBackendOnly = "OperatorBackendOnly";

    /// <summary>Config key overriding the operator backend's clientId (env var <c>Auth__BackendClientId</c>).</summary>
    public const string BackendClientIdKey = "Auth:BackendClientId";

    /// <summary>The operator backend's caller name in Program.cs's caller list.</summary>
    internal const string BackendCallerName = "Backend";

    /// <summary>The mgmt-tests journey suite's caller name in Program.cs's caller list (ADR-0009).</summary>
    internal const string MgmtTestsCallerName = "MgmtTests";

    /// <summary>The clientId the operator backend asserts by default.</summary>
    public const string BackendClientIdDefault = "epr-register-enrol-backend";

    /// <summary>
    /// Claim added by <see cref="ClientIdAuthenticationHandler"/> to a caller
    /// listed in <see cref="ClientIdAuthenticationOptions.ReadOnlyClientIds"/>.
    /// </summary>
    public const string AccessClaimType = "client:access";

    /// <summary>The only value of <see cref="AccessClaimType"/>.</summary>
    public const string ReadOnlyAccess = "read-only";

    /// <summary>Config key overriding the Admin UI's clientId (env var <c>Auth__AdminUiClientId</c>).</summary>
    public const string AdminUiClientIdKey = "Auth:AdminUiClientId";

    /// <summary>The Admin UI's caller name in Program.cs's caller list.</summary>
    internal const string AdminUiCallerName = "AdminUi";

    /// <summary>The clientId the Admin UI asserts by default.</summary>
    public const string AdminUiClientIdDefault = "epr-register-enrol-admin";

    public static void AddCallerAccessPolicies(this AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.DefaultPolicy = new AuthorizationPolicyBuilder(ClientIdDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new FullAccessCallerRequirement())
            .Build();

        options.AddPolicy(
            ReadOnlyCallerAllowed,
            policy =>
                policy
                    .AddAuthenticationSchemes(ClientIdDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .AddRequirements(new ReadOnlyCallerMethodRequirement())
        );

        options.AddPolicy(
            OperatorBackendOnly,
            policy =>
                policy
                    .AddAuthenticationSchemes(ClientIdDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .AddRequirements(new FullAccessCallerRequirement(), new OperatorBackendCallerRequirement())
        );
    }

    internal static bool IsReadOnlyCaller(ClaimsPrincipal user) =>
        user.HasClaim(AccessClaimType, ReadOnlyAccess);
}

/// <summary>Refuses read-only callers outright (the default policy).</summary>
public sealed class FullAccessCallerRequirement : IAuthorizationRequirement;

/// <summary>Refuses a read-only caller unless the request is GET or HEAD.</summary>
public sealed class ReadOnlyCallerMethodRequirement : IAuthorizationRequirement;

/// <summary>Refuses any caller that is not the operator backend.</summary>
public sealed class OperatorBackendCallerRequirement : IAuthorizationRequirement;

/// <summary>
/// Handles all three requirements. Every refusal of a read-only caller is logged at
/// Error with the caller, user, method and path: a read-only client asking for
/// anything it may not have is either a defect in that client or a stolen
/// credential, and both need to be noticed.
/// </summary>
internal sealed class CallerAccessAuthorizationHandler(
    ILogger<CallerAccessAuthorizationHandler> logger,
    IOptionsMonitor<ClientIdAuthenticationOptions> authOptions
) : IAuthorizationHandler
{
    private const string UnknownValue = "(unknown)";

    public Task HandleAsync(AuthorizationHandlerContext context)
    {
        var readOnly = CallerAccessPolicies.IsReadOnlyCaller(context.User);
        var http = context.Resource as HttpContext;

        foreach (var requirement in context.PendingRequirements.ToList())
        {
            switch (requirement)
            {
                case FullAccessCallerRequirement or ReadOnlyCallerMethodRequirement when !readOnly:
                    context.Succeed(requirement);
                    break;
                case ReadOnlyCallerMethodRequirement when IsReadMethod(http):
                    Log(LogLevel.Information, "allowed", context.User, http);
                    context.Succeed(requirement);
                    break;
                case FullAccessCallerRequirement:
                case ReadOnlyCallerMethodRequirement:
                    Log(LogLevel.Error, "refused", context.User, http);
                    context.Fail(new AuthorizationFailureReason(this, "Read-only caller"));
                    break;
                case OperatorBackendCallerRequirement when IsOperatorBackend(context.User):
                    context.Succeed(requirement);
                    break;
                case OperatorBackendCallerRequirement:
                    LogNotOperatorBackend(context.User, http);
                    context.Fail(new AuthorizationFailureReason(this, "Not the operator backend"));
                    break;
            }
        }

        return Task.CompletedTask;
    }

    private bool IsOperatorBackend(ClaimsPrincipal user) =>
        user.FindFirstValue("client_id") is { } clientId
        && authOptions
            .Get(ClientIdDefaults.AuthenticationScheme)
            .OperatorBackendClientIds.Contains(clientId);

    // RA-600: another full-access caller asking for an operator-backend-only route is a
    // defect in that caller; Warning, so it is noticed without paging like a read-only refusal.
    private void LogNotOperatorBackend(ClaimsPrincipal user, HttpContext? http)
    {
        var caller = CallerIdentity.From(user);
        logger.LogWarning(
            "Caller {ClientId} (user {UserId}) refused: {Method} {Path} is for the operator backend only.",
            caller.ClientId,
            caller.UserId,
            http?.Request.Method ?? UnknownValue,
            http?.Request.Path.Value ?? UnknownValue
        );
    }

    private static bool IsReadMethod(HttpContext? http) =>
        http is not null
        && (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method));

    // RA-751: the epic asks that upstream logs show the calling client and
    // the signed-in user for every Admin UI request: Information when it is
    // allowed, Error when it is refused.
    private void Log(LogLevel level, string outcome, ClaimsPrincipal user, HttpContext? http)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }
        var caller = CallerIdentity.From(user);
#pragma warning disable CA2254 // One fixed template; only the level varies.
        logger.Log(
            level,
            "Read-only caller {ClientId} (user {UserId}) {Outcome}: {Method} {Path}.",
            caller.ClientId,
            caller.UserId,
            outcome,
            http?.Request.Method ?? UnknownValue,
            http?.Request.Path.Value ?? UnknownValue
        );
#pragma warning restore CA2254
    }
}
