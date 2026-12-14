using CloudSwitch.Persistence.Domain;
using CloudSwitch.Persistence.Repositories;

namespace CloudSwitch.Notifications.Authentication;

public sealed record NotificationAccount(Guid Id, string Issuer, string Subject, string? Username);

public interface ICurrentAccount
{
    Task<NotificationAccount> GetAsync(CancellationToken cancellationToken, System.Security.Claims.ClaimsPrincipal? principal = null);
}

public sealed record ExternalIdentity(string Issuer, string Subject, string? Username);

public interface ICurrentUser
{
    ExternalIdentity? Identity { get; }
}

public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public ExternalIdentity? Identity => FromPrincipal(accessor.HttpContext?.User);

    public static ExternalIdentity? FromPrincipal(System.Security.Claims.ClaimsPrincipal? principal)
    {
        var issuer = principal?.FindFirst("iss")?.Value;
        var subject = principal?.FindFirst("sub")?.Value;
        return principal?.Identity?.IsAuthenticated == true
            && !string.IsNullOrWhiteSpace(issuer) && !string.IsNullOrWhiteSpace(subject)
            ? new ExternalIdentity(issuer, subject, principal.FindFirst("preferred_username")?.Value)
            : null;
    }
}

public sealed class CurrentAccount(ICurrentUser currentUser, UserRepository users) : ICurrentAccount
{
    public async Task<NotificationAccount> GetAsync(CancellationToken cancellationToken, System.Security.Claims.ClaimsPrincipal? principal = null)
    {
        var identity = (principal is null ? currentUser.Identity : HttpCurrentUser.FromPrincipal(principal))
            ?? throw new InvalidOperationException("An authenticated identity is required.");
        var user = await users.GetOrCreateAsync(
            User.Register(identity.Issuer, identity.Subject, identity.Username, DateTimeOffset.UtcNow), cancellationToken);
        return new NotificationAccount(user.Id, user.Issuer, user.Subject, user.Username);
    }
}
