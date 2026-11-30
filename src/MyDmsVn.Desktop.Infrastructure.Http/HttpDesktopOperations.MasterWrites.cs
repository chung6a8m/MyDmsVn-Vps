using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;

namespace MyDmsVn.Desktop.Infrastructure.Http
{
    public sealed partial class HttpDesktopOperations
    {
        internal Task<ApiResponse<T>> SendCatalogAsync<T>(string kind, int? target, HttpMethod method,
            string route, object body, object intent, CancellationToken token)
        {
            if (_settings.Mode != HttpDesktopOperationMode.MasterWriteV1)
                return SendUnjournaledAsync<T>(kind, target, method, route, body, null, token);

            var proof = MasterWriteProtocol.CatalogRequestFingerprint(kind, target, intent);
            return SendMasterWriteAsync<T>(kind, target, method, route, body, proof, null, token);
        }

        internal Task<ApiResponse<T>> SendSecurityAsync<T>(string? kind, string legacyKind, int? target,
            string route, object body, long? expectedVersion, CancellationToken token)
        {
            if (_settings.Mode != HttpDesktopOperationMode.MasterWriteV1)
                return SendUnjournaledAsync<T>(legacyKind, legacyKind == "Security.Mutate" ? null : target,
                    HttpMethod.Post, route, body, expectedVersion, token);
            if (kind == null || SecurityWriteProtocol.Scope(kind) is not MasterWriteScope scope ||
                target <= 0 || target.HasValue != scope.RequiresTarget)
                return Task.FromResult(Fail<T>("Operation.InvalidRequest", "The Security operation identity is invalid."));
            return SendMasterWriteAsync<T>(kind, target, HttpMethod.Post, route, body, RandomProof(), expectedVersion, token);
        }

        private static string RandomProof()
        {
            var bytes = new byte[32];
            using var random = RandomNumberGenerator.Create();
            random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        private async Task<ApiResponse<T>> SendMasterWriteAsync<T>(string kind, int? target, HttpMethod method,
            string route, object body, string proof, long? expectedVersion, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (HasPending()) return PendingFailure<T>();
                if (!_session.TryCapture(expectedVersion, out var generation, out _, out _))
                    return HttpDesktopTransport.SessionChanged<T>();
                var actor = _session.CurrentUser?.UserId ?? 0;
                if (actor <= 0) return HttpDesktopTransport.SessionChanged<T>();
                var headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MasterWriteProtocol.Header] = MasterWriteProtocol.Version
                };
                var context = await _transport.SendAsync<JObject>(HttpMethod.Get, "/api/v2/operations/context",
                    null, token, generation, headers).ConfigureAwait(false);
                if (!context.IsSuccess) return ApiResponse<T>.Failure(context.Error!);
                var data = context.Data;
                var epoch = (string?)data?["deploymentEpoch"];
                if (!Guid.TryParseExact(epoch, "D", out var parsed) || parsed == Guid.Empty ||
                    epoch != parsed.ToString("D") || (string?)data?["contractVersion"] != MasterWriteProtocol.Version ||
                    data?["actorUserId"]?.Type != JTokenType.Integer || (int?)data["actorUserId"] != actor ||
                    !(data["supportedKinds"] is JArray kinds) ||
                    !kinds.Any(item => item.Type == JTokenType.String && (string?)item == kind))
                    return Fail<T>("Operation.InvalidContext", "The server does not support this protected write.");
                token.ThrowIfCancellationRequested();
                if (!_session.IsCurrent(generation)) return HttpDesktopTransport.SessionChanged<T>();

                var record = NewRecord(actor, MasterWriteProtocol.Version, kind, method, route, target, epoch, proof);
                if (!Persist(record)) return Fail<T>("Operation.PersistenceUnavailable",
                    "The pending intent could not be preserved; the write was not dispatched.");
                headers["Idempotency-Key"] = record.OperationId;
                headers["X-MyDmsVn-Deployment-Epoch"] = epoch!;
                headers["X-MyDmsVn-Operation-Fingerprint"] = proof;
                return await DispatchAsync<T>(record, method, route, body, generation, headers, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is JsonException || error is ArgumentException ||
                error is FormatException || error is OverflowException || error is InvalidCastException)
            {
                return Fail<T>("Operation.InvalidContext", "The server operation context is invalid.");
            }
            finally { _gate.Release(); }
        }

        private async Task<DesktopWriteRecoveryResult> CheckMasterWriteAsync(DesktopPendingWriteInfo snapshot,
            CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var record = Current();
                if (record == null || record.OperationId != snapshot.OperationId ||
                    record.Protocol != MasterWriteProtocol.Version ||
                    _session.CurrentUser?.UserId != record.ActorUserId ||
                    !_session.TryCapture(null, out var generation, out _, out _))
                    return MasterWriteUnknown();

                var headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MasterWriteProtocol.Header] = MasterWriteProtocol.Version,
                    ["X-MyDmsVn-Deployment-Epoch"] = record.DeploymentEpoch!,
                    ["X-MyDmsVn-Operation-Fingerprint"] = record.Fingerprint
                };
                var status = await _transport.SendAsync<JObject>(HttpMethod.Get,
                    "/api/v2/operations/" + record.OperationId + "/resolution", null,
                    token, generation, headers).ConfigureAwait(false);
                var data = status.Data;
                var scope = MasterWriteProtocol.Scope(record.Kind);
                if (!status.IsSuccess || data == null ||
                    (string?)data["contractVersion"] != record.Protocol ||
                    (string?)data["operationId"] != record.OperationId ||
                    (string?)data["deploymentEpoch"] != record.DeploymentEpoch ||
                    data["actorUserId"]?.Type != JTokenType.Integer || (int?)data["actorUserId"] != record.ActorUserId ||
                    (string?)data["operationKind"] != record.Kind ||
                    (string?)data["method"] != record.Method ||
                    scope == null || (string?)data["routeScope"] != scope.Route ||
                    !MatchesMasterWriteTarget(data["requestTargetId"], record.TargetId) ||
                    (string?)data["requestFingerprint"] != record.Fingerprint ||
                    (string?)data["state"] != "COMMITTED" ||
                    data["resultId"]?.Type != JTokenType.Integer || (int?)data["resultId"] is not int resultId || resultId <= 0 ||
                    (record.TargetId.HasValue && resultId != record.TargetId.Value) ||
                    !ValidMasterWriteOutcome(record.Kind, data["security"]) || !_session.IsCurrent(generation))
                    return MasterWriteUnknown();

                Clear(record);
                HttpDesktopOperationDiagnostics.RecordDisposition(record.OperationId, "JournalCommitted");
                return new DesktopWriteRecoveryResult("COMMITTED",
                    "The server confirmed result ID " + resultId.ToString(CultureInfo.InvariantCulture) +
                    ". Desktop will load current data when you close this dialog.", true,
                    operationKind: record.Kind, resultId: resultId);
            }
            catch (Exception error) when (error is JsonException || error is ArgumentException ||
                error is FormatException || error is OverflowException || error is InvalidCastException)
            {
                return MasterWriteUnknown();
            }
            finally { _gate.Release(); }
        }

        private static bool ValidMasterWriteOutcome(string kind, JToken? outcome)
        {
            if (SecurityWriteProtocol.Scope(kind) == null) return outcome == null || outcome.Type == JTokenType.Null;
            if (!(outcome is JObject security) || security["revision"]?.Type != JTokenType.Integer ||
                (long?)security["revision"] < 0 || security["changed"]?.Type != JTokenType.Boolean)
                return false;
            if (security["relatedRevision"] is JToken revision && revision.Type != JTokenType.Null &&
                (revision.Type != JTokenType.Integer || (long?)revision < 0))
                return false;
            return kind.EndsWith(".Import", StringComparison.Ordinal)
                ? security["addedCount"]?.Type == JTokenType.Integer && (int?)security["addedCount"] >= 0
                : security["addedCount"] == null || security["addedCount"]!.Type == JTokenType.Null;
        }

        private static bool MatchesMasterWriteTarget(JToken? field, long? target) =>
            target.HasValue ? field?.Type == JTokenType.Integer && (long?)field == target :
            field == null || field.Type == JTokenType.Null;

        private static DesktopWriteRecoveryResult MasterWriteUnknown() => new DesktopWriteRecoveryResult("UNKNOWN",
            "No exact authorized journal result is available. The write remains fenced.");
    }
}
