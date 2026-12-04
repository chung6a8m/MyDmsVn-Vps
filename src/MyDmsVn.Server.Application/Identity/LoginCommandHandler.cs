using System;
using System.Threading;
using System.Threading.Tasks;
using ErrorOr;
#if VPS06B_MEDIATOR
using Mediator;
#else
using MediatR;
#endif
using MyDmsVn.Contracts;

namespace MyDmsVn.Server.Application.Identity
{
    internal sealed class LoginCommandHandler
        : IRequestHandler<LoginCommand, ErrorOr<CurrentUserDto>>
    {
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<CurrentUserDto>> IRequestHandler<LoginCommand, ErrorOr<CurrentUserDto>>.Handle(LoginCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<CurrentUserDto>>(Handle(message, cancellationToken));
#endif

        private readonly IUserStore _userStore;
        private readonly IPasswordHasher _passwordHasher;
        private readonly ILegacyPasswordVerifier _legacyPasswordVerifier;
        private readonly ISecurityAuditWriter _auditWriter;
        private readonly IUtcClock _clock;

        public LoginCommandHandler(
            IUserStore userStore,
            IPasswordHasher passwordHasher,
            ILegacyPasswordVerifier legacyPasswordVerifier,
            ISecurityAuditWriter auditWriter,
            IUtcClock clock)
        {
            _userStore = userStore;
            _passwordHasher = passwordHasher;
            _legacyPasswordVerifier = legacyPasswordVerifier;
            _auditWriter = auditWriter;
            _clock = clock;
        }

        public async Task<ErrorOr<CurrentUserDto>> Handle(
            LoginCommand request,
            CancellationToken cancellationToken)
        {
            var normalizedUsername = UsernameNormalizer.Normalize(request.Username);
            var user = await _userStore
                .FindByNormalizedUsernameAsync(normalizedUsername, cancellationToken)
                .ConfigureAwait(false);

            if (user == null)
            {
                _passwordHasher.VerifyForTiming(request.Password);
                await AuditAsync(null, SecurityAuditOutcome.Failed, cancellationToken)
                    .ConfigureAwait(false);
                return InvalidCredentials();
            }

            if (!user.IsActive)
            {
                _passwordHasher.VerifyForTiming(request.Password);
                await AuditAsync(user.UserId, SecurityAuditOutcome.Disabled, cancellationToken)
                    .ConfigureAwait(false);
                return InvalidCredentials();
            }

            var isCurrentAlgorithm = IsCurrentAlgorithm(user);
            var verified = VerifyCredentials(user, request.Password);

            if (!verified)
            {
                await AuditAsync(user.UserId, SecurityAuditOutcome.Failed, cancellationToken)
                    .ConfigureAwait(false);
                return InvalidCredentials();
            }

            var credential = new VerifiedCredential(user.UserId, user.PasswordHash, user.PasswordSalt, user.PasswordAlgorithm);
            if (!isCurrentAlgorithm || _passwordHasher.NeedsRehash(user.PasswordHash))
            {
                var replacement = new PasswordReplacement(
                    user.UserId,
                    user.PasswordHash,
                    user.PasswordSalt,
                    user.PasswordAlgorithm,
                    _passwordHasher.Hash(request.Password),
                    string.Empty,
                    _passwordHasher.Algorithm,
                    _clock.UtcNow);
                var replaced = await _userStore
                    .TryReplacePasswordAsync(replacement, cancellationToken)
                    .ConfigureAwait(false);
                if (!replaced)
                {
                    var refreshedUser = await _userStore
                        .FindByNormalizedUsernameAsync(normalizedUsername, cancellationToken)
                        .ConfigureAwait(false);
                    if (refreshedUser == null ||
                        refreshedUser.UserId != user.UserId ||
                        !refreshedUser.IsActive ||
                        !VerifyCredentials(refreshedUser, request.Password))
                    {
                        await AuditAsync(
                                user.UserId,
                                SecurityAuditOutcome.RehashFailed,
                                cancellationToken)
                            .ConfigureAwait(false);
                        return InvalidCredentials();
                    }

                    user = refreshedUser;
                    credential = new VerifiedCredential(user.UserId, user.PasswordHash, user.PasswordSalt, user.PasswordAlgorithm);
                }
                else
                {
                    credential = new VerifiedCredential(user.UserId, replacement.PasswordHash, replacement.PasswordSalt, replacement.PasswordAlgorithm);
                }
            }

            await AuditAsync(user.UserId, SecurityAuditOutcome.Succeeded, cancellationToken)
                .ConfigureAwait(false);
            request.SetVerifiedCredential(credential);
            return new CurrentUserDto(user.UserId, user.Username, user.DisplayName);
        }

        private bool VerifyCredentials(UserAccount user, string password)
        {
            if (IsCurrentAlgorithm(user))
            {
                return _passwordHasher.Verify(password, user.PasswordHash);
            }

            _passwordHasher.VerifyForTiming(password);
            return _legacyPasswordVerifier.Supports(user.PasswordAlgorithm) &&
                _legacyPasswordVerifier.Verify(
                    user.PasswordAlgorithm,
                    password,
                    user.PasswordHash,
                    user.PasswordSalt);
        }

        private bool IsCurrentAlgorithm(UserAccount user)
        {
            return string.Equals(
                user.PasswordAlgorithm,
                _passwordHasher.Algorithm,
                StringComparison.Ordinal);
        }

        private Task AuditAsync(
            int? userId,
            SecurityAuditOutcome outcome,
            CancellationToken cancellationToken)
        {
            return _auditWriter.WriteAsync(
                new SecurityAuditEntry(
                    SecurityAuditAction.Authentication,
                    outcome,
                    userId,
                    _clock.UtcNow),
                businessOperationCommitted: false,
                cancellationToken);
        }

        private static Error InvalidCredentials()
        {
            return Error.Unauthorized(
                "Auth.InvalidCredentials",
                "The username or password is invalid.");
        }
    }
}
