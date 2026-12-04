using System;
using System.Collections.Generic;
using System.Linq;

namespace MyDmsVn.Contracts;

public static class SecurityWriteProtocol
{
    public static IReadOnlyList<string> Kinds { get; } = Array.AsReadOnly(new[]
    {
        "Security.User.Create", "Security.User.Update", "Security.User.SetActive",
        "Security.User.SetPassword", "Security.User.SetMembership", "Security.User.SetPermission",
        "Security.Role.Create", "Security.Role.Update", "Security.Role.SetActive", "Security.Role.SetPermission",
        "Security.User.Import", "Security.Role.Import"
    });

    public const string ConflictCode = "Security.RevisionConflict";
    public const string ConflictCasePrefix = "security-conflict-";
    public static bool IsVersionedMutation(string kind) => Scope(kind)?.RequiresTarget == true;

    public static string? MutationKind(int target, int operation)
    {
        var subject = target switch { 0 => "User", 1 => "Role", _ => null };
        var action = operation switch
        {
            0 => "Create", 1 => "Update", 2 => "SetActive", 3 => "SetPassword",
            4 => "SetMembership", 5 => "SetPermission", _ => null
        };
        if (subject == null || action == null) return null;
        var kind = "Security." + subject + "." + action;
        return Kinds.Contains(kind, StringComparer.Ordinal) ? kind : null;
    }

    public static string? ImportKind(int target) => target switch
    {
        0 => "Security.User.Import",
        1 => "Security.Role.Import",
        _ => null
    };

    public static MasterWriteScope? Scope(string kind)
    {
        if (!Kinds.Contains(kind, StringComparer.Ordinal)) return null;
        var route = kind.EndsWith(".Import", StringComparison.Ordinal) ? "/api/v1/security/import/apply" : "/api/v1/security/mutations";
        return new MasterWriteScope("POST", route, !kind.EndsWith(".Create", StringComparison.Ordinal));
    }
}
