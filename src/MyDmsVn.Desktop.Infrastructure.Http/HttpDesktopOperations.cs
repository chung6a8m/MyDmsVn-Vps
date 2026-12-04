using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.Infrastructure.Http.Wire;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MyDmsVn.Desktop.Infrastructure.Http
{
    /// <summary>
    /// One Windows-owner-scoped durable write fence. No send or same-key replay can occur
    /// while a prior write is unresolved; even a process crash cannot release the fence.
    /// </summary>
    public sealed partial class HttpDesktopOperations : IExactDesktopWriteRecovery
    {
        private readonly HttpDesktopTransport _transport;
        private readonly HttpDesktopSession _session;
        private readonly HttpDesktopOperationSettings _settings;
        private readonly IHttpPendingWriteStore _store;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private HttpPendingWriteRecord? _pending;
        private DesktopWriteCertificate? _lastCertificate;

        public HttpDesktopOperations(HttpDesktopTransport transport, HttpDesktopSession session,
            HttpDesktopOperationSettings settings, IHttpPendingWriteStore store)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _pending = _store.Load(); // fail closed on bad DPAPI / ACL / malformed data
        }

        public event EventHandler? PendingChanged;
        public string? PendingOperationId => Pending?.OperationId;

        public DesktopPendingWriteInfo? Pending
        {
            get
            {
                // Read through to detect another Desktop process; never trust a stale empty cache.
                var record = _store.Load();
                if (record == null) return null;
                return new DesktopPendingWriteInfo(record.OperationId, record.ActorUserId,
                    record.Protocol, record.Kind, record.Method, record.Route, record.TargetId,
                    record.DeploymentEpoch, record.Fingerprint, record.CreatedUtc, record.RelatedRoleId);
            }
        }

        public Task<ApiResponse<T>> SendAsync<T>(
            string kind, long? target, HttpMethod method, string route,
            object body, long? expectedVersion, CancellationToken cancellationToken) =>
            SendAsync<T>(kind, target, method, route, body, expectedVersion, cancellationToken, null);

        internal async Task<ApiResponse<T>> SendAsync<T>(
            string kind, long? target, HttpMethod method, string route,
            object body, long? expectedVersion, CancellationToken cancellationToken, Action? preserveDraft,
            SalesSubmissionBarrier? barrier = null)
        {
            // Cover the operation semaphore and the read-only context GET. This
            // observer can keep the draft in memory while another request reauthenticates.
            if (preserveDraft != null)
                expectedVersion ??= _session.Version;
            using var preflight = preserveDraft != null && expectedVersion is long originalGeneration
                ? _session.ObserveRefreshExpiry(originalGeneration, preserveDraft)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (HasPending()) return PendingFailure<T>();
                if (!_session.TryCapture(expectedVersion, out var generation, out _, out _))
                    return HttpDesktopTransport.SessionChanged<T>();
                var actor = _session.CurrentUser?.UserId ?? 0;
                if (actor <= 0 || !_session.IsCurrent(generation))
                    return HttpDesktopTransport.SessionChanged<T>();

                var protocol = (_settings.Mode == HttpDesktopOperationMode.Web5 || _settings.Mode == HttpDesktopOperationMode.MasterWriteV1) ? "web5" :
                    _settings.Mode == HttpDesktopOperationMode.Web4 ? "web4" : "legacy";
                string? epoch = null;
                string fingerprint;
                var scope = RouteScope(kind);
                if (protocol != "legacy")
                {
                    var web5 = protocol == "web5";
                    var context = await _transport.SendAsync<JObject>(HttpMethod.Get,
                        web5 ? "/api/v2/operations/context" : "/api/v1/operations/context",
                        null, cancellationToken, generation).ConfigureAwait(false);
                    if (!context.IsSuccess) return ApiResponse<T>.Failure(context.Error!);
                    epoch = (string?)context.Data!["deploymentEpoch"];
                    var contract = (string?)context.Data["contractVersion"];
                    var actorId = (int?)context.Data["actorUserId"];
                    if (!Guid.TryParseExact(epoch, "D", out var parsedEpoch) ||
                        parsedEpoch == Guid.Empty || epoch != parsedEpoch.ToString("D") ||
                        (web5 ? contract != "web5-resolution-v1" ||
                            (bool?)context.Data["sameKeyResendEnabled"] != false
                            : contract != "web4-v1") || actorId != actor)
                        return Fail<T>("Operation.InvalidContext",
                            "The server operation context is not compatible.");
                    try { fingerprint = HttpDesktopOperationFingerprint.Compute(kind, target, body); }
                    catch (Exception error) when (error is ArgumentException ||
                        error is FormatException || error is OverflowException)
                    {
                        return Fail<T>("Operation.InvalidRequest",
                            "The operation cannot be encoded safely.");
                    }
                }
                else
                    fingerprint = RequestFingerprint(method, route, body);

                cancellationToken.ThrowIfCancellationRequested();
                if (!_session.IsCurrent(generation))
                    return HttpDesktopTransport.SessionChanged<T>();

                var record = NewRecord(actor, protocol, kind, method, route, target, epoch, fingerprint);
                try { barrier?.MarkSubmitted(Guid.Parse(record.OperationId)); }
                catch (Exception error) when (IsCheckpointFailure(error))
                {
                    return Fail<T>("Sales.DraftCheckpointUnavailable",
                        "The draft could not be marked for submission. Review the local draft before saving again.");
                }
                if (!Persist(record)) return Fail<T>("Operation.PersistenceUnavailable",
                    "The pending intent could not be preserved; the write was not dispatched.");
                var headers = protocol == "legacy" ? null :
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["Idempotency-Key"] = record.OperationId,
                        ["X-MyDmsVn-Deployment-Epoch"] = epoch!,
                    };
                preflight?.Dispose();
                return await DispatchAsync<T>(record, method, route, body, generation, headers, cancellationToken, preserveDraft, barrier)
                    .ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        /// <summary>
        /// Catalog / Security writes have no server journal. Readback can assist an operator,
        /// but without the original body a GET is NOT a commit or rollback certificate.
        /// </summary>
        public async Task<ApiResponse<T>> SendUnjournaledAsync<T>(
            string kind, long? target, HttpMethod method, string route,
            object body, long? expectedVersion, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (HasPending()) return PendingFailure<T>();
                if (!_session.TryCapture(expectedVersion, out var generation, out _, out _))
                    return HttpDesktopTransport.SessionChanged<T>();
                var actor = _session.CurrentUser?.UserId ?? 0;
                if (actor <= 0) return HttpDesktopTransport.SessionChanged<T>();
                var fingerprint = kind.StartsWith("Security.", StringComparison.Ordinal) ? RandomProof() : RequestFingerprint(method, route, body);
                var record = NewRecord(actor, "readback", kind, method, route, target, null, fingerprint);
                if (!Persist(record)) return Fail<T>("Operation.PersistenceUnavailable",
                    "The pending intent could not be preserved; the write was not dispatched.");
                return await DispatchAsync<T>(record, method, route, body, generation, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        private static ApiResponse<T> UnsentCheckpointFailure<T>() =>
            Fail<T>("Sales.DraftCheckpointUnavailable",
                "The unsent draft could not be returned to editing. Review its saved checkpoint.");

        private static bool IsCheckpointFailure(Exception error) =>
            error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException ||
            error is CryptographicException || error is System.Security.SecurityException ||
            error is JsonException || error is NotSupportedException || error is FormatException ||
            error is ArgumentException;

        /// <summary>
        /// All failures after dispatch are ambiguous unless accompanied by an independently
        /// verified terminal certificate. In particular 401/403/404/409/500/503/timeout
        /// MUST NOT erase a durable fence just because a response was received.
        /// </summary>
        private async Task<ApiResponse<T>> DispatchAsync<T>(
            HttpPendingWriteRecord record, HttpMethod method, string route, object body,
            long generation, IReadOnlyDictionary<string, string>? headers, CancellationToken token,
            Action? preserveDraft = null, SalesSubmissionBarrier? barrier = null)
        {
            ApiResponse<T> result;
            var notDispatched = false;
            bool restoreFailed = false;
            Action? beforeReauthentication = preserveDraft == null && barrier == null ? null : () =>
            {
                // Refresh failed before the transport attempted this request.
                preserveDraft?.Invoke();
                try { _store.Clear(record); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                    error is InvalidOperationException || error is CryptographicException)
                {
                    // Keep the durable fence and surface UNKNOWN if cleanup failed.
                    return;
                }
                notDispatched = true;
                try { barrier?.RestoreUnsent(Guid.Parse(record.OperationId)); }
                catch (Exception error) when (IsCheckpointFailure(error)) { restoreFailed = true; }
                NotifyPendingCleared();
            };
            try
            {
                if (barrier != null && token.IsCancellationRequested)
                {
                    beforeReauthentication!();
                    if (restoreFailed) return UnsentCheckpointFailure<T>();
                    if (!notDispatched) return Unknown<T>(record);
                    token.ThrowIfCancellationRequested();
                }
                result = await _transport.SendAsync<T>(method, route, body, token,
                    generation, headers, beforeReauthentication).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId,
                    notDispatched ? "NotDispatched" : "Unknown");
                throw; // Cancellation after dispatch cannot determine the outcome.
            }

            if (notDispatched)
            {
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "NotDispatched");
                return restoreFailed ? UnsentCheckpointFailure<T>() : result;
            }
            if (!result.IsSuccess)
            {
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "Unknown");
                // A bare 409 is never sufficient. Read the durable disposition under
                // the original operation identity and current authenticated session.
                if (record.Protocol == MasterWriteProtocol.Version && headers != null &&
                    headers.ContainsKey(CatalogRowVersion.Header) &&
                    result.Error?.Code == CatalogRowVersion.ConflictCode)
                {
                    if (await TryResolveRevisionConflictAsync(record, CatalogRowVersion.ConflictCode, generation, token).ConfigureAwait(false))
                        return ApiResponse<T>.Failure(new ApiError(ApiStatusCode.Conflict,
                            CatalogRowVersion.ConflictCode,
                            "This record has changed. Nothing was saved by this operation. Your edits are retained; reload the record and review before saving a new intent.",
                            correlationId: result.Error.CorrelationId));
                    return ApiResponse<T>.Failure(new ApiError(ApiStatusCode.Conflict,
                        "Operation.OutcomeUnknown",
                        "The server reported a Catalog version conflict, but its terminal certificate was not verified. Your editor remains unchanged; check the pending operation before saving.",
                        correlationId: record.OperationId));
                }
                if (record.Protocol == MasterWriteProtocol.Version && SecurityWriteProtocol.IsVersionedMutation(record.Kind) &&
                    result.Error?.Code == SecurityWriteProtocol.ConflictCode &&
                    await TryResolveRevisionConflictAsync(record, SecurityWriteProtocol.ConflictCode, generation, token).ConfigureAwait(false))
                    return ApiResponse<T>.Failure(new ApiError(ApiStatusCode.Conflict, SecurityWriteProtocol.ConflictCode,
                        "The Security assignment changed. Reload and review before submitting a new change.",
                        correlationId: result.Error.CorrelationId));
                return Unknown<T>(record);
            }
            Clear(record); // no silent success if the file cannot be removed
            HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "Acknowledged");
            return result;
        }

        /// <summary>Only a fully matching, retained COMMITTED journal outcome can recover a success.</summary>
        public Task<ApiResponse<T>> ResolvePendingAsync<T>(CancellationToken cancellationToken) =>
            ResolvePendingAsync<T>(null, cancellationToken);

        private async Task<ApiResponse<T>> ResolvePendingAsync<T>(DesktopPendingWriteInfo? expected, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var record = Current();
                if (record == null) return Fail<T>("Operation.NoPending", "No pending write exists.");
                if (expected != null && !Matches(record, expected)) return Unknown<T>(record);
                if (record.Protocol != "web4" && record.Protocol != "web5") return Unknown<T>(record);
                var result = await ReadJournalAsync(record, cancellationToken).ConfigureAwait(false);
                if (result == null || (string?)result["state"] != "COMMITTED" ||
                    !(result["outcome"] is JObject outcome))
                    return Unknown<T>(record);
                ApiResponse<T> decoded;
                try
                {
                    decoded = V1WireMapper.DecodeResponse<T>(outcome, ApiStatusCode.Ok);
                    if (!decoded.IsSuccess || !ValidResultId(record, outcome))
                        return Unknown<T>(record);
                }
                catch (Exception error) when (error is JsonException || error is ArgumentException ||
                    error is FormatException || error is NullReferenceException || error is OverflowException)
                { return Unknown<T>(record); }

                Clear(record);
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "JournalCommitted");
                return decoded;
            }
            finally { _gate.Release(); }
        }

        public async Task<DesktopWriteRecoveryResult> CheckAsync(CancellationToken cancellationToken)
        {
            _lastCertificate = null;
            var snapshot = Pending;
            if (snapshot == null)
                return new DesktopWriteRecoveryResult("CLEAR", "There is no pending write.", true);
            if (_session.CurrentUser?.UserId != snapshot.ActorUserId || !_session.IsAuthenticated)
                return new DesktopWriteRecoveryResult("UNKNOWN",
                    "Sign in as the original active actor with the original operation grants. Do not post again.");
            if (snapshot.Protocol == "readback")
                return await ReadbackAsync(snapshot, cancellationToken).ConfigureAwait(false);
            if (snapshot.Protocol == "legacy")
                return new DesktopWriteRecoveryResult("UNKNOWN",
                    "Legacy writes have no journal. Authorized operator reconciliation is required.");

            if (snapshot.Protocol == MasterWriteProtocol.Version)
                return await CheckMasterWriteAsync(snapshot, cancellationToken).ConfigureAwait(false);

            var resolved = await ResolvePendingAsync<JObject>(snapshot, cancellationToken).ConfigureAwait(false);
            if (resolved.IsSuccess)
                return new DesktopWriteRecoveryResult("COMMITTED",
                    "Exact retained journal result matched. The fence was cleared. Refresh the document from the server.",
                    true);
            var record = Current();
            if (record == null)
                return new DesktopWriteRecoveryResult("CLEAR", "The pending write has been cleared.", true);
            if (!Matches(record, snapshot)) return MasterWriteUnknown();
            if (!_session.TryCapture(null, out var generation, out _, out _)) return MasterWriteUnknown();
            var envelope = await ReadJournalAsync(record, cancellationToken).ConfigureAwait(false);
            var certificate = _session.IsCurrent(generation) ? ReadCertificate(snapshot, envelope, generation) : null;
            if (certificate != null)
                return RememberCertificate(certificate);
            return new DesktopWriteRecoveryResult("UNKNOWN",
                "No exact committed result or terminal certificate is available. Preserve the fence and escalate.");
        }

        public Task<DesktopWriteRecoveryResult> AcceptCertifiedNotExecutedAsync(CancellationToken cancellationToken) =>
            _lastCertificate is DesktopWriteCertificate certificate
                ? AcceptCertifiedNotExecutedAsync(certificate, cancellationToken)
                : Task.FromResult(MasterWriteUnknown());

        public async Task<DesktopWriteRecoveryResult> AcceptCertifiedNotExecutedAsync(
            DesktopWriteCertificate certificate, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var record = Current();
                if (record == null || !Matches(record, certificate.Pending) ||
                    (record.Protocol != "web5" && record.Protocol != MasterWriteProtocol.Version) ||
                    _session.CurrentUser?.UserId != record.ActorUserId ||
                    !_session.TryCapture(certificate.SessionGeneration, out var generation, out _, out _))
                    return MasterWriteUnknown();
                var master = record.Protocol == MasterWriteProtocol.Version;
                var data = master
                    ? (await ReadMasterWriteAsync(record, generation, cancellationToken).ConfigureAwait(false)).Data
                    : await ReadJournalAsync(record, cancellationToken).ConfigureAwait(false);
                var fresh = ReadCertificate(certificate.Pending, data, generation);
                if (fresh == null || fresh.DecisionId != certificate.DecisionId || fresh.CaseId != certificate.CaseId ||
                    fresh.DecidedAtUtc != certificate.DecidedAtUtc || fresh.RejectionCode != certificate.RejectionCode || !_session.IsCurrent(generation))
                    return MasterWriteUnknown();
                if (master && !await RefreshMasterWriteBaselineAsync(record, generation, cancellationToken,
                    fresh.RejectionCode).ConfigureAwait(false))
                    return new DesktopWriteRecoveryResult("UNKNOWN",
                        "The certificate matched, but the current authorized baseline could not be loaded. The write remains fenced.");
                if (!TryClearForSession(record, generation, cancellationToken)) return MasterWriteUnknown();
                _lastCertificate = null;
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "CertifiedNotExecuted");
                return new DesktopWriteRecoveryResult("NOT_EXECUTED",
                    fresh.RejectionCode == CatalogRowVersion.ConflictCode
                        ? "The original Catalog edit was rejected because the row version changed. Reload and review the record before a new save."
                        : fresh.RejectionCode == SecurityWriteProtocol.ConflictCode
                        ? "The Security assignment changed. Review current assignments before submitting a new change."
                        : "The original intent is certified NOT_EXECUTED. Continue from current data with a new command.",
                    true, fresh.CaseId, master ? record.Kind : null, master ? (int?)record.TargetId : null,
                    rejectionCode: fresh.RejectionCode);
            }
            catch (Exception error) when (error is JsonException || error is ArgumentException ||
                error is FormatException || error is OverflowException || error is InvalidCastException)
            {
                return MasterWriteUnknown("Operation.ResponseMismatch");
            }
            finally { _gate.Release(); }
        }

        private DesktopWriteRecoveryResult RememberCertificate(DesktopWriteCertificate certificate)
        {
            _lastCertificate = certificate;
            return new DesktopWriteRecoveryResult("NOT_EXECUTED",
                certificate.RejectionCode == CatalogRowVersion.ConflictCode
                    ? "The server durably rejected the stale Catalog version. Confirm the certificate and reload the record before a new save."
                    : certificate.RejectionCode == SecurityWriteProtocol.ConflictCode
                    ? "The server rejected the stale Security revision. Confirm the certificate to load current assignments for review."
                    : "The server recorded an audited NOT_EXECUTED certificate. Confirm it to continue from current data.",
                false, certificate.CaseId, certificate: certificate);
        }

        private static DesktopWriteCertificate? ReadCertificate(DesktopPendingWriteInfo pending, JObject? data, long generation)
        {
            if (data == null || (string?)data["state"] != "NOT_EXECUTED" ||
                (pending.Protocol == "web5" ? data["outcome"]?.Type != JTokenType.Null :
                    !Absent(data["resultId"]) || !Absent(data["security"])) ||
                !(data["terminal"] is JObject terminal) || !ValidTerminal(terminal))
                return null;
            string? rejectionCode = null;
            if (!Absent(data["rejectionCode"]))
            {
                if (pending.Protocol != MasterWriteProtocol.Version || !pending.TargetId.HasValue ||
                    data["rejectionCode"]?.Type != JTokenType.String) return null;
                rejectionCode = (string?)data["rejectionCode"];
                if (rejectionCode == CatalogRowVersion.ConflictCode)
                {
                    if (pending.Method != "PUT" || !CatalogRowVersion.IsVersionedMutation(pending.Kind) ||
                        (string?)terminal["caseId"] != "rv-conflict-" + pending.OperationId) return null;
                }
                else if (rejectionCode == SecurityWriteProtocol.ConflictCode)
                {
                    var scope = SecurityWriteProtocol.Scope(pending.Kind);
                    if (scope?.RequiresTarget != true || pending.Method != scope.Method || pending.Route != scope.Route ||
                        (string?)terminal["caseId"] != SecurityWriteProtocol.ConflictCasePrefix + pending.OperationId) return null;
                }
                else return null;
            }
            else if (pending.Protocol == MasterWriteProtocol.Version && SecurityWriteProtocol.IsVersionedMutation(pending.Kind) &&
                (string?)terminal["caseId"] == SecurityWriteProtocol.ConflictCasePrefix + pending.OperationId)
                return null;
            return new DesktopWriteCertificate(pending, (string)terminal["decisionId"]!,
                (string)terminal["caseId"]!, (string)terminal["decidedAtUtc"]!, generation, rejectionCode);
        }

        private bool TryClearForSession(HttpPendingWriteRecord record, long generation, CancellationToken token)
        {
            try
            {
                if (!_session.TryRunForCurrent(generation, () =>
                {
                    token.ThrowIfCancellationRequested();
                    _store.Clear(record);
                })) return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            catch (Exception error) when (error is InvalidOperationException || error is IOException ||
                error is UnauthorizedAccessException || error is CryptographicException) { return false; }
            NotifyPendingCleared();
            return true;
        }

        private static bool Absent(JToken? value) => value == null || value.Type == JTokenType.Null;

        private static bool Matches(HttpPendingWriteRecord record, DesktopPendingWriteInfo pending) =>
            record.OperationId == pending.OperationId && record.ActorUserId == pending.ActorUserId &&
            record.Protocol == pending.Protocol && record.Kind == pending.Kind &&
            record.Method == pending.Method && record.Route == pending.Route &&
            record.RelatedRoleId == pending.RelatedRoleId && record.TargetId == pending.TargetId && record.DeploymentEpoch == pending.DeploymentEpoch &&
            record.Fingerprint == pending.Fingerprint && record.CreatedUtc == pending.CreatedUtc;

        private async Task<DesktopWriteRecoveryResult> ReadbackAsync(
            DesktopPendingWriteInfo record, CancellationToken cancellationToken)
        {
            var route = record.Route;
            if (record.Kind.StartsWith("Catalog.", StringComparison.Ordinal) &&
                record.TargetId.HasValue)
            {
                if (route.EndsWith("/active", StringComparison.Ordinal))
                    route = route.Substring(0, route.Length - "/active".Length);
                var result = await _transport.SendAsync<JObject>(HttpMethod.Get,
                    route, null, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                    return new DesktopWriteRecoveryResult("READBACK_OBSERVED",
                        "Authorized catalog readback succeeded. Compare the exact original intended change with server state and retain the fence pending an audited operator decision.");
            }
            else if (record.Kind.StartsWith("Security.", StringComparison.Ordinal))
            {
                var users = await _transport.SendAsync<JToken>(HttpMethod.Get,
                    "/api/v1/security/users", null, cancellationToken).ConfigureAwait(false);
                var roles = await _transport.SendAsync<JToken>(HttpMethod.Get,
                    "/api/v1/security/roles", null, cancellationToken).ConfigureAwait(false);
                if (users.IsSuccess && roles.IsSuccess)
                    return new DesktopWriteRecoveryResult("READBACK_OBSERVED",
                        "Authorized security readback succeeded. Compare authoritative assignments and revisions; an audited operator decision is still required.");
            }
            return new DesktopWriteRecoveryResult("UNKNOWN",
                "Readback unavailable, insufficient, or unauthorized. The fence remains in force.");
        }

        private async Task<JObject?> ReadJournalAsync(
            HttpPendingWriteRecord record, CancellationToken cancellationToken)
        {
            if (_session.CurrentUser?.UserId != record.ActorUserId ||
                !_session.TryCapture(null, out var generation, out _, out _))
                return null;
            var route = record.Protocol == "web5"
                ? "/api/v2/operations/" + record.OperationId + "/resolution"
                : "/api/v1/operations/" + record.OperationId;
            var headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-MyDmsVn-Deployment-Epoch"] = record.DeploymentEpoch!,
                ["X-MyDmsVn-Operation-Fingerprint"] = record.Fingerprint,
            };
            var status = await _transport.SendAsync<JObject>(HttpMethod.Get, route, null,
                cancellationToken, generation, headers).ConfigureAwait(false);
            if (!status.IsSuccess || status.Data == null) return null;
            var data = status.Data;
            if ((string?)data["deploymentEpoch"] != record.DeploymentEpoch ||
                (string?)data["operationId"] != record.OperationId ||
                (string?)data["operationKind"] != record.Kind ||
                (string?)data["method"] != record.Method ||
                (string?)data["routeScope"] != RouteScope(record.Kind) ||
                (string?)data["requestFingerprint"] != record.Fingerprint ||
                (string?)data["requestTargetId"] != record.TargetId?.ToString(CultureInfo.InvariantCulture))
                return null;
            if (record.Protocol == "web5" &&
                ((string?)data["contractVersion"] != "web5-resolution-v1" ||
                 (int?)data["actorUserId"] != record.ActorUserId))
                return null;
            return data;
        }

        private static bool ValidResultId(HttpPendingWriteRecord record, JObject envelope)
        {
            if (!(envelope["data"] is JObject data)) return false;
            var field = record.Kind.StartsWith("Sales.", StringComparison.Ordinal) ? "saleId" : "receiptId";
            var text = (string?)data[field];
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return false;
            return !record.TargetId.HasValue || record.TargetId.Value == id;
        }

        private static bool ValidTerminal(JObject terminal)
        {
            if (terminal.Count != 3) return false;
            var decision = (string?)terminal["decisionId"];
            var caseId = (string?)terminal["caseId"];
            var date = (string?)terminal["decidedAtUtc"];
            if (!Guid.TryParseExact(decision, "D", out var guid) ||
                guid.ToString("D") != decision || decision![14] != '4' ||
                "89ab".IndexOf(decision[19]) < 0 ||
                string.IsNullOrEmpty(caseId) || caseId!.Length > 128 ||
                caseId.Any(c => !(char.IsLetterOrDigit(c) && c <= 127 || c == '_' || c == '-')))
                return false;
            return DateTime.TryParseExact(date, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var when) && when.Kind == DateTimeKind.Utc && when <= DateTime.UtcNow.AddMinutes(5);
        }

        private static HttpPendingWriteRecord NewRecord(int actor, string protocol, string kind,
            HttpMethod method, string route, long? target, string? epoch, string fingerprint) =>
            new HttpPendingWriteRecord
            {
                ActorUserId = actor, OperationId = Guid.NewGuid().ToString("D"),
                Protocol = protocol, Kind = kind, Method = method.Method,
                Route = route, TargetId = target, DeploymentEpoch = epoch,
                Fingerprint = fingerprint, CreatedUtc = DateTime.UtcNow,
            };

        private static string RequestFingerprint(HttpMethod method, string route, object body)
        {
            var value = method.Method + "\n" + route + "\n" +
                V1WireMapper.SerializeRequest(body);
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value)))
                    .Replace("-", "").ToLowerInvariant();
        }

        private bool HasPending()
        {
            _pending = _store.Load();
            return _pending != null;
        }

        private HttpPendingWriteRecord? Current()
        {
            _pending = _store.Load();
            return _pending;
        }

        private bool Persist(HttpPendingWriteRecord record)
        {
            try { _store.Save(record); }
            catch (Exception error) when (error is IOException ||
                error is UnauthorizedAccessException || error is InvalidOperationException ||
                error is CryptographicException)
            { return false; }
            _pending = record;
            PendingChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        private void Clear(HttpPendingWriteRecord record)
        {
            _store.Clear(record);
            NotifyPendingCleared();
        }

        private void NotifyPendingCleared()
        {
            _pending = null;
            PendingChanged?.Invoke(this, EventArgs.Empty);
        }

        private static string RouteScope(string kind) => kind switch
        {
            "Sales.Create" => "/api/v1/sales-receipts",
            "Sales.Update" => "/api/v1/sales-receipts/{saleId}/draft",
            "Sales.Post" => "/api/v1/sales-receipts/{saleId}/post",
            "Receipt.Create" => "/api/v1/goods-receipts",
            "Receipt.Update" => "/api/v1/goods-receipts/{receiptId}/draft",
            "Receipt.Post" => "/api/v1/goods-receipts/{receiptId}/post",
            _ => throw new ArgumentException("Unknown journal operation kind.", nameof(kind)),
        };

        private static ApiResponse<T> PendingFailure<T>() =>
            Fail<T>("Operation.PendingRecovery",
                "An earlier write has an UNKNOWN outcome. Do not post again; inspect the recovery case.");

        private static ApiResponse<T> Unknown<T>(HttpPendingWriteRecord record) =>
            ApiResponse<T>.Failure(new ApiError(ApiStatusCode.Conflict, "Operation.OutcomeUnknown",
                "The outcome remains UNKNOWN. Never retry or resend the original write.",
                correlationId: record.OperationId));

        private static ApiResponse<T> Fail<T>(string code, string message) =>
            HttpDesktopTransport.Fail<T>(ApiStatusCode.Conflict, code, message);
    }
}
