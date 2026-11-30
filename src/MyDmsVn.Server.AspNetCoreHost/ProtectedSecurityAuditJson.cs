using System;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyDmsVn.Server.Application.Identity;

namespace MyDmsVn.Server.HttpHost;

internal static class ProtectedSecurityAuditJson
{
    internal static byte[] Encode(SecurityAuditEntry entry)
    {
        var category = entry.DocumentType switch
        {
            "WebAuthSessionReplay" or "WebAuthRefresh" or "WebAuthLogout" or "WebAuthThrottled" => entry.DocumentType,
            _ => "Application"
        };
        var correlation = entry.CorrelationId != null &&
            Regex.IsMatch(entry.CorrelationId, @"\A[A-Za-z0-9_-]{1,128}\z")
                ? entry.CorrelationId : null;
        // Keep the existing Linux JSONL contract: ordered allowlisted fields,
        // explicit nulls, UTF-8 without a BOM, and a single LF record terminator.
        var record = new
        {
            category,
            action = Enum.IsDefined(typeof(SecurityAuditAction), entry.Action) ? entry.Action.ToString() : "Unknown",
            outcome = Enum.IsDefined(typeof(SecurityAuditOutcome), entry.Outcome) ? entry.Outcome.ToString() : "Unknown",
            userId = entry.UserId > 0 ? (int?)entry.UserId : null,
            correlationId = correlation,
            utc = entry.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture)
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        }) + "\n");
    }
}
