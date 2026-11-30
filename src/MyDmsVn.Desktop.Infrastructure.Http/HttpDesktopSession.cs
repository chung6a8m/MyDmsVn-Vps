using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;

namespace MyDmsVn.Desktop.Infrastructure.Http
{
    /// <summary>In-memory credentials and generation fencing; never persists Bearer or refresh secrets.</summary>
    public sealed class HttpDesktopSession : IDesktopSession, IDesktopSessionActivity, IAsyncDesktopSignOut
    {
        private readonly object _sync = new object();
        private readonly List<RefreshExpiryObserver> _refreshExpiryObservers = new List<RefreshExpiryObserver>();
        private readonly DesktopSessionOptions _options;
        private readonly IMonotonicClock _clock;
        private DesktopSessionState _state;
        private CurrentUserDto? _user;
        private string? _accessToken;
        private DateTime _expiresUtc;
        private long _version;
        private bool _expiredByRefresh;
        private TimeSpan _lastActivity;
        private Func<Task>? _revoke;

        public HttpDesktopSession(DesktopSessionOptions options, IMonotonicClock clock)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        public event EventHandler? SessionChanged;

        public bool IsAuthenticated { get { lock (_sync) return _state == DesktopSessionState.Authenticated; } }
        public DesktopSessionState State { get { lock (_sync) return _state; } }
        public CurrentUserDto? CurrentUser { get { lock (_sync) return _user; } }
        public long Version { get { lock (_sync) return _version; } }

        internal void RegisterRevoke(Func<Task> revoke)
        {
            _revoke = revoke ?? throw new ArgumentNullException(nameof(revoke));
        }

        internal bool TryBeginLogin(out long generation)
        {
            lock (_sync)
            {
                if (_state == DesktopSessionState.Authenticated ||
                    _state == DesktopSessionState.Authenticating ||
                    _state == DesktopSessionState.LoggingOut)
                {
                    generation = _version;
                    return false;
                }

                _version++;
                generation = _version;
                _state = DesktopSessionState.Authenticating;
                ClearUnsafe();
            }

            SessionChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        internal void CancelLogin(long generation)
        {
            var changed = false;
            lock (_sync)
            {
                if (_state == DesktopSessionState.Authenticating && _version == generation)
                {
                    _version++;
                    _state = DesktopSessionState.Unauthenticated;
                    ClearUnsafe();
                    changed = true;
                }
            }

            if (changed) SessionChanged?.Invoke(this, EventArgs.Empty);
        }

        internal bool IsAuthenticating(long generation)
        {
            lock (_sync)
                return _state == DesktopSessionState.Authenticating && _version == generation;
        }

        internal bool TrySignIn(long generation, CurrentUserDto user, string token,
            DateTime expiresUtc, CancellationToken cancellationToken)
        {
            if (user == null || string.IsNullOrWhiteSpace(token) ||
                expiresUtc <= DateTime.UtcNow)
                return false;
            lock (_sync)
            {
                if (cancellationToken.IsCancellationRequested ||
                    _state != DesktopSessionState.Authenticating || _version != generation)
                    return false;
                _version++;
                _user = user;
                _accessToken = token;
                _expiresUtc = expiresUtc;
                _lastActivity = _clock.Elapsed;
                _state = DesktopSessionState.Authenticated;
            }

            SessionChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        internal bool TryCapture(long? expectedVersion, out long generation,
            out string token, out DateTime expiresUtc)
        {
            bool expired;
            bool accepted;
            lock (_sync)
            {
                expired = ExpireIdleUnsafe();
                generation = _version;
                accepted = _state == DesktopSessionState.Authenticated &&
                    (!expectedVersion.HasValue || expectedVersion.Value == generation) &&
                    !string.IsNullOrEmpty(_accessToken);
                token = accepted ? _accessToken! : string.Empty;
                expiresUtc = accepted ? _expiresUtc : DateTime.MinValue;
            }

            if (expired) SessionChanged?.Invoke(this, EventArgs.Empty);
            return accepted;
        }

        internal bool IsCurrent(long generation)
        {
            lock (_sync)
                return _state == DesktopSessionState.Authenticated && _version == generation;
        }

        internal bool TryRunForCurrent(long generation, Action action)
        {
            lock (_sync)
            {
                if (_state != DesktopSessionState.Authenticated || _version != generation)
                    return false;
                action();
                return true;
            }
        }

        internal bool TryRefresh(long generation, string token, DateTime expiresUtc)
        {
            if (string.IsNullOrWhiteSpace(token) || expiresUtc <= DateTime.UtcNow)
                return false;
            lock (_sync)
            {
                if (_state != DesktopSessionState.Authenticated || _version != generation)
                    return false;
                _accessToken = token;
                _expiresUtc = expiresUtc;
                return true;
            }
        }

        internal bool ExpiredByRefresh(long generation)
        {
            lock (_sync) return ExpiredByRefreshUnsafe(generation);
        }

        private bool ExpiredByRefreshUnsafe(long generation) =>
            _state == DesktopSessionState.Expired && _version == generation + 1 && _expiredByRefresh;

        internal IDisposable? ObserveRefreshExpiry(long generation, Action callback)
        {
            lock (_sync)
            {
                if (_state == DesktopSessionState.Authenticated && _version == generation)
                {
                    var observer = new RefreshExpiryObserver(this, callback);
                    _refreshExpiryObservers.Add(observer);
                    return observer;
                }

                if (!ExpiredByRefreshUnsafe(generation)) return null;
            }

            callback();
            return null;
        }

        internal void RequireReauthentication(long generation, Action? beforeNotification = null,
            bool refreshFailed = false)
        {
            var changed = false;
            RefreshExpiryObserver[]? observers = null;
            lock (_sync)
            {
                if (_state == DesktopSessionState.Authenticated && _version == generation)
                {
                    _version++;
                    _state = DesktopSessionState.Expired;
                    if (refreshFailed && _refreshExpiryObservers.Count != 0)
                        observers = _refreshExpiryObservers.ToArray();
                    ClearUnsafe();
                    _expiredByRefresh = refreshFailed;
                    changed = true;
                }
            }

            if (!changed) return;
            try
            {
                // Save the local snapshot before the session event cancels and scrubs the editor.
                // Call outside the session lock because draft recovery reads session state.
                if (observers != null)
                    foreach (var observer in observers)
                        observer.Notify();
                beforeNotification?.Invoke();
            }
            finally { SessionChanged?.Invoke(this, EventArgs.Empty); }
        }

        public void RecordUserActivity()
        {
            var expired = false;
            lock (_sync)
            {
                expired = ExpireIdleUnsafe();
                if (!expired && _state == DesktopSessionState.Authenticated)
                    _lastActivity = _clock.Elapsed;
            }

            if (expired) SessionChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool ExpireIfIdle()
        {
            bool expired;
            lock (_sync) expired = ExpireIdleUnsafe();
            if (expired) SessionChanged?.Invoke(this, EventArgs.Empty);
            return expired;
        }

        public void SignOut() => SignOutAsync().GetAwaiter().GetResult();

        public async Task SignOutAsync()
        {
            Func<Task>? revoke;
            lock (_sync)
            {
                if (_state == DesktopSessionState.LoggingOut)
                    return;
                revoke = _state == DesktopSessionState.Authenticated ? _revoke : null;
                _version++;
                _state = DesktopSessionState.LoggingOut;
                ClearUnsafe();
            }
            SessionChanged?.Invoke(this, EventArgs.Empty);
            if (revoke != null)
            {
                try
                {
                    // Compatibility callers can still wait synchronously.
                    await Task.Run(revoke).ConfigureAwait(false);
                }
                catch (Exception) { /* Local credentials are already invalidated. */ }
            }
            lock (_sync)
            {
                if (_state == DesktopSessionState.LoggingOut)
                    _state = DesktopSessionState.Unauthenticated;
            }
            SessionChanged?.Invoke(this, EventArgs.Empty);
        }

        private bool ExpireIdleUnsafe()
        {
            if (_state != DesktopSessionState.Authenticated ||
                _clock.Elapsed - _lastActivity < _options.IdleTimeout)
                return false;
            _version++;
            _state = DesktopSessionState.Expired;
            ClearUnsafe();
            return true;
        }

        private sealed class RefreshExpiryObserver : IDisposable
        {
            private readonly HttpDesktopSession _session;
            private readonly Action _callback;

            internal RefreshExpiryObserver(HttpDesktopSession session, Action callback)
            {
                _session = session;
                _callback = callback;
            }

            internal void Notify() => _callback();

            public void Dispose()
            {
                // Once the expiry transition has taken the observer, it owns delivery.
                lock (_session._sync) _session._refreshExpiryObservers.Remove(this);
            }
        }

        private void ClearUnsafe()
        {
            _refreshExpiryObservers.Clear();
            _expiredByRefresh = false;
            _user = null;
            _accessToken = null;
            _expiresUtc = DateTime.MinValue;
        }
    }

    public sealed class HttpMonotonicClock : IMonotonicClock
    {
        private readonly long _origin = Stopwatch.GetTimestamp();
        public TimeSpan Elapsed => TimeSpan.FromSeconds(
            (Stopwatch.GetTimestamp() - _origin) / (double)Stopwatch.Frequency);
    }
}
