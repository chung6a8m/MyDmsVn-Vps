using System;
using System.Threading;
using System.Threading.Tasks;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MyDmsVn.Server.Infrastructure.Security.Tests")]

namespace MyDmsVn.Server.Application.Identity;

// Contains only the exact credential state observed by the login handler. Keep it off the wire.
public sealed class VerifiedCredential
{
    private readonly string _hash;
    private readonly string _salt;
    private readonly string _algorithm;

    internal VerifiedCredential(int userId, string hash, string salt, string algorithm)
    {
        UserId = userId;
        _hash = hash;
        _salt = salt;
        _algorithm = algorithm;
    }

    public int UserId { get; }

    public bool Matches(int userId, string hash, string salt, string algorithm) =>
        userId == UserId && hash == _hash && salt == _salt && algorithm == _algorithm;
}

public interface IWebAuthSessionStore
{
    Task<WebAuthSessionToken?> IssueAsync(VerifiedCredential credential, CancellationToken cancellationToken);
    Task<WebAuthSessionToken?> RotateAsync(string refreshToken, CancellationToken cancellationToken);
    Task RevokeAsync(string refreshToken, CancellationToken cancellationToken);
    Task<CurrentUser?> GetActiveUserAsync(Guid sessionId, int userId, CancellationToken cancellationToken);
}

// Server-only handoff to the cookie writer. Never serialize this object into a response or log.
public sealed class WebAuthSessionToken
{
    public WebAuthSessionToken(Guid sessionId, CurrentUser user, string refreshToken,
        DateTime expiresAtUtc, DateTime absoluteExpiresAtUtc)
    {
        SessionId = sessionId;
        User = user;
        RefreshToken = refreshToken;
        ExpiresAtUtc = expiresAtUtc;
        AbsoluteExpiresAtUtc = absoluteExpiresAtUtc;
    }

    public Guid SessionId { get; }
    public CurrentUser User { get; }
    public string RefreshToken { get; }
    public DateTime ExpiresAtUtc { get; }
    public DateTime AbsoluteExpiresAtUtc { get; }
}
