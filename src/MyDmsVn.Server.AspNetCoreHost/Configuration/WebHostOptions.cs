using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MyDmsVn.Server.HttpHost;

public sealed class WebHostOptions
{
    private readonly IReadOnlyDictionary<string, byte[]> _keys;
    public WebHostOptions(string publicOrigin, string issuer, string audience, string activeKeyId,
        IReadOnlyDictionary<string, byte[]> validationKeys, int clockSkewSeconds = 30,
        int maximumRequestBytes = 1048576, int accessLifetimeMinutes = 10, bool web4Enabled = false, bool web5Enabled = false,
        bool web6ResendEligibilityEnabled = false, string? web6CandidateId = null,
        string? web6CandidateRoot = null, string? securityAuditPath = null, bool desktopApiEnabled = false,
        string? laptopNativeAuditRoot = null)
    {
        if (!Uri.TryCreate(publicOrigin, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.UserInfo.Length != 0 || publicOrigin != origin.GetLeftPart(UriPartial.Authority))
            throw new ArgumentException("An exact HTTPS public origin is required.", nameof(publicOrigin));
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri) || issuerUri.Scheme != "https" ||
            issuerUri.UserInfo.Length != 0 || issuer.Length > 256 || issuerUri.Query.Length != 0 || issuerUri.Fragment.Length != 0)
            throw new ArgumentException("An HTTPS issuer is required.", nameof(issuer));
        if (string.IsNullOrWhiteSpace(audience) || audience.Length > 128 || audience.Any(char.IsWhiteSpace))
            throw new ArgumentException("An audience is required.", nameof(audience));
        if (validationKeys == null || validationKeys.Count == 0 || validationKeys.Count > 5 ||
            validationKeys.Any(pair => !ValidKeyId(pair.Key) || pair.Value == null || pair.Value.Length < 32) ||
            !ValidKeyId(activeKeyId) || !validationKeys.ContainsKey(activeKeyId))
            throw new ArgumentException("A bounded allowlist of signing keys is required.", nameof(validationKeys));
        if (clockSkewSeconds < 0 || clockSkewSeconds > 30) throw new ArgumentOutOfRangeException(nameof(clockSkewSeconds));
        if (maximumRequestBytes < 1024 || maximumRequestBytes > 1048576) throw new ArgumentOutOfRangeException(nameof(maximumRequestBytes));
        if (accessLifetimeMinutes < 1 || accessLifetimeMinutes > 15) throw new ArgumentOutOfRangeException(nameof(accessLifetimeMinutes));
        if (web6ResendEligibilityEnabled
            ? !web5Enabled || web6CandidateId == null || !Regex.IsMatch(web6CandidateId, "\\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\\z", RegexOptions.CultureInvariant)
            : web6CandidateId != null)
            throw new ArgumentException("WEB6 resend eligibility requires exact web5 mode and a bounded candidate.", nameof(web6CandidateId));
        if (laptopNativeAuditRoot != null && (!OperatingSystem.IsWindows() || !origin.IsLoopback ||
            !web5Enabled || web6ResendEligibilityEnabled || web6CandidateRoot != null))
            throw new ArgumentException("LaptopNative audit requires Windows loopback and WEB5.", nameof(laptopNativeAuditRoot));

        var securityAuditRoot = laptopNativeAuditRoot ?? web6CandidateRoot;
        if (securityAuditRoot != null || securityAuditPath != null)
        {
            if ((!web6ResendEligibilityEnabled && laptopNativeAuditRoot == null) || !IsCanonicalLocalPath(securityAuditRoot) ||
                !IsCanonicalLocalPath(securityAuditPath) ||
                !securityAuditPath!.StartsWith(securityAuditRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("Protected audit storage requires an absolute path inside its root.", nameof(securityAuditPath));
        }
        PublicOrigin = publicOrigin; Issuer = issuer; Audience = audience; ActiveKeyId = activeKeyId;
        ClockSkewSeconds = clockSkewSeconds; MaximumRequestBytes = maximumRequestBytes; AccessLifetimeMinutes = accessLifetimeMinutes;
        Web4Enabled = web4Enabled || web5Enabled;
        Web5Enabled = web5Enabled;
        DesktopApiEnabled = desktopApiEnabled;
        Web6ResendEligibilityEnabled = web6ResendEligibilityEnabled;
        Web6CandidateId = web6CandidateId;
        SecurityAuditRoot = securityAuditRoot;
        SecurityAuditPath = securityAuditPath;
        _keys = new ReadOnlyDictionary<string, byte[]>(validationKeys.ToDictionary(p => p.Key, p => (byte[])p.Value.Clone(), StringComparer.Ordinal));
    }
    public string PublicOrigin { get; }
    public string Issuer { get; }
    public string Audience { get; }
    public string ActiveKeyId { get; }
    public int ClockSkewSeconds { get; }
    public int MaximumRequestBytes { get; }
    public int AccessLifetimeMinutes { get; }
    public bool Web4Enabled { get; }
    public bool Web5Enabled { get; }
    public bool DesktopApiEnabled { get; }
    public bool Web6ResendEligibilityEnabled { get; }
    public string? Web6CandidateId { get; }
    internal string? SecurityAuditRoot { get; }
    internal string? SecurityAuditPath { get; }
    internal byte[]? FindKey(string keyId) => _keys.TryGetValue(keyId, out var value) ? (byte[])value.Clone() : null;
    private static bool ValidKeyId(string value) => value != null && Regex.IsMatch(value, "\\A[A-Za-z0-9_-]{1,64}\\z");

    private static bool IsCanonicalLocalPath(string? value)
    {
        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Linux))
        {
            // The host accepts only exact absolute Unix paths: no dot segments,
            // duplicate separators, Windows-style aliases or Unicode controls.
            // Directory and inode ownership is validated again by the Linux sink.
            return value != null && value.StartsWith("/", StringComparison.Ordinal) &&
                value.Length > 1 && !value.EndsWith("/", StringComparison.Ordinal) &&
                value.IndexOf('\\') < 0 &&
                string.Equals(Path.GetFullPath(value), value, StringComparison.Ordinal) &&
                value.Substring(1).Split('/').All(part => part.Length > 0 &&
                    part != "." && part != ".." && part.All(c => c >= 32 && c != 127));
        }
        if (value == null || !Regex.IsMatch(value, "\\A[A-Za-z]:\\\\") ||
            value.IndexOf(':', 2) >= 0 || value.IndexOf('/') >= 0 ||
            !string.Equals(Path.GetFullPath(value), value, StringComparison.OrdinalIgnoreCase))
            return false;

        return value.Substring(3).Split('\\').All(part =>
            part.Length > 0 && !part.EndsWith(".", StringComparison.Ordinal) && !part.EndsWith(" ", StringComparison.Ordinal) &&
            !Regex.IsMatch(part, "\\A(?:CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\\.|\\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static int ReadAccessLifetime(Func<string, string?> readSetting)
    {
        var configured = readSetting("MYDMSVN_WEB_ACCESS_LIFETIME_MINUTES");
        if (configured == null) return 10;
        if (!int.TryParse(configured, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes))
            throw new FormatException();
        return minutes;
    }
    public static WebHostOptions FromEnvironment() => Read(Environment.GetEnvironmentVariable);

    // Native-owned configuration parser. Keep the existing environment contract.
    internal static WebHostOptions Read(Func<string, string?> readSetting)
    {
        try
        {
            string Required(string name) => readSetting(name) ?? throw new InvalidOperationException();
            var keys = Required("MYDMSVN_WEB_JWT_KEYS").Split(',').Select(entry => entry.Split(':'))
                .ToDictionary(parts => parts.Length == 2 ? parts[0] : throw new FormatException(), parts => Convert.FromBase64String(parts[1]), StringComparer.Ordinal);
            var mode = Required("MYDMSVN_WEB_OPERATION_MODE");
            var web4 = mode switch
            {
                "legacy-web11" => false,
                "web4" => true,
                "web5" => true,
                _ => throw new FormatException()
            };
            var resendValue = readSetting("MYDMSVN_WEB6_RESEND_ELIGIBILITY");
            var resend = resendValue switch
            {
                null or "disabled" => false,
                "receipt-v1" => true,
                _ => throw new FormatException()
            };
            var desktop = readSetting("MYDMSVN_WEB_DESKTOP_API");
            var desktopEnabled = desktop switch
            {
                null or "disabled" => false,
                "enabled" => true,
                _ => throw new FormatException()
            };
            var candidate = readSetting("MYDMSVN_WEB6_CANDIDATE_ID");
            if (candidate == "") candidate = null;
            var candidateRoot = readSetting("MYDMSVN_WEB6_CANDIDATE_ROOT");
            var laptopNativeAuditRoot = readSetting("MYDMSVN_LAPTOP_NATIVE_AUDIT_ROOT");
            var auditPath = readSetting("MYDMSVN_WEB_SECURITY_AUDIT_PATH");
            if (resend && (candidateRoot == null || auditPath == null)) throw new FormatException();
            return new WebHostOptions(Required("MYDMSVN_WEB_ORIGIN"), Required("MYDMSVN_WEB_JWT_ISSUER"),
                Required("MYDMSVN_WEB_JWT_AUDIENCE"), Required("MYDMSVN_WEB_JWT_ACTIVE_KID"), keys,
                accessLifetimeMinutes: ReadAccessLifetime(readSetting), web4Enabled: web4, web5Enabled: mode == "web5",
                web6ResendEligibilityEnabled: resend, web6CandidateId: candidate,
                web6CandidateRoot: candidateRoot, securityAuditPath: auditPath, desktopApiEnabled: desktopEnabled,
                laptopNativeAuditRoot: laptopNativeAuditRoot);
        }
        catch (Exception exception) when (exception is ArgumentException || exception is FormatException ||
            exception is InvalidOperationException || exception is IndexOutOfRangeException || exception is IOException ||
            exception is NotSupportedException || exception is System.Security.SecurityException)
        { throw new InvalidOperationException("WEB2 configuration is missing or invalid."); }
    }
}
