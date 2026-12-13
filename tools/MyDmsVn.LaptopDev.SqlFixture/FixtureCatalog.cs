using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MyDmsVn.LaptopDev.SqlFixture;

internal sealed record Actor(string Name, bool Active, string[] Permissions);

internal sealed record FixtureCatalog(int SchemaVersion, string Profile, string Purpose, int SchemaTarget,
    string Owner, Actor[] Actors, string[] OracleTables, string[] SupportedProbes, string[] DeferredProbes)
{
    internal static FixtureCatalog Read(string path, NativeConfig config)
    {
        var fixture = JsonSerializer.Deserialize<FixtureCatalog>(File.ReadAllText(path), Program.Json);
        Check.That(fixture is { SchemaVersion: 1 } && fixture.Profile == config.FixtureProfile &&
            fixture.SchemaTarget == config.SchemaTarget && fixture.Purpose == config.Purpose &&
            fixture.Actors.Count(a => a.Name == fixture.Owner && a.Active) == 1 &&
            fixture.Actors.All(a => Regex.IsMatch(a.Name, @"\A[a-z][a-z0-9_]{2,45}\z", RegexOptions.CultureInvariant)) &&
            fixture.Actors.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() == fixture.Actors.Length &&
            fixture.OracleTables.All(t => Regex.IsMatch(t, @"\A[A-Z][A-Za-z0-9]{1,63}\z", RegexOptions.CultureInvariant)) &&
            fixture.OracleTables.Distinct(StringComparer.Ordinal).Count() == fixture.OracleTables.Length,
            "FixtureManifestInvalid");
        return fixture!;
    }
}

internal sealed class ProductSecurity
{
    private const string Infrastructure = "MyDmsVn.Server.Infrastructure";
    private const string Application = "MyDmsVn.Server.Application";
    private readonly AssemblyLoadContext _context;
    private readonly string _root;
    private readonly Type _hasher;
    private readonly Type _normalizer;
    private readonly Type _policy;
    private readonly Type _schema;
    private readonly Type _runtime;
    private readonly Type _binding;

    internal ProductSecurity(string root)
    {
        _root = Path.GetFullPath(root);
        _context = new AssemblyLoadContext("VerifiedLaptopProduct");
        _context.Resolving += (_, assembly) =>
        {
            var path = Path.Combine(_root, assembly.Name + ".dll");
            return File.Exists(path) ? _context.LoadFromAssemblyPath(path) : null;
        };
        _hasher = RequiredType(Infrastructure, "Identity.BcryptPasswordHasher");
        _normalizer = RequiredType(Application, "Identity.UsernameNormalizer");
        _policy = RequiredType(Application, "Identity.NewPasswordPolicy");
        _schema = RequiredType(Infrastructure, "Operations.SqlWeb5SchemaCompatibilityChecker");
        _runtime = RequiredType(Infrastructure, "Operations.SqlWebRuntimePrincipalValidator");
        _binding = RequiredType(Infrastructure, "Operations.SqlSuperuserBindingValidator");
        // Resolve the required shape before the helper can open SQL for a write.
        Check.That(_schema.GetConstructor(new[]
        {
            typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool), typeof(bool), typeof(bool)
        }) != null && _runtime.GetConstructor(Enumerable.Repeat(typeof(bool), 6).ToArray()) != null &&
            _runtime.GetMethod("ValidateAsync") != null && _binding.GetMethod("ValidateAsync") != null &&
            _schema.GetMethod("CheckAsync") != null && _hasher.GetMethod("Hash", new[] { typeof(string) }) != null &&
            _hasher.GetConstructor(new[] { typeof(int) }) != null &&
            _normalizer.GetMethod("Normalize", new[] { typeof(string) }) != null &&
            _policy.GetMethod("IsAcceptable", new[] { typeof(string), typeof(string) }) != null,
            "PinnedProductApiUnsupported");
    }

    private Type RequiredType(string assembly, string type) =>
        _context.LoadFromAssemblyPath(Path.Combine(_root, assembly + ".dll"))
            .GetType(assembly + "." + type, throwOnError: true)!;

    internal (string Normalized, string Hash, string Algorithm) PrepareActor(string name, string password)
    {
        Check.That((bool)_policy.GetMethod("IsAcceptable")!.Invoke(null, new object[] { password, name })!,
            "SyntheticPasswordRejected");
        var constructor = _hasher.GetConstructor(new[] { typeof(int) })!;
        var hasher = constructor.Invoke(new[] { constructor.GetParameters()[0].DefaultValue });
        return (Normalize(name),
            (string)_hasher.GetMethod("Hash")!.Invoke(hasher, new object[] { password })!,
            (string)_hasher.GetProperty("Algorithm")!.GetValue(hasher)!);
    }

    internal string Normalize(string name) =>
        (string)_normalizer.GetMethod("Normalize")!.Invoke(null, new object[] { name })!;

    internal void CheckSchema(string connection, int schema)
    {
        bool versioned = schema >= 18;
        bool latest = schema == 23;
        var validator = Activator.CreateInstance(_schema, connection, versioned, versioned, versioned, versioned,
            latest, latest, latest, latest, latest)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var task = (Task)_schema.GetMethod("CheckAsync")!.Invoke(validator, new object[] { timeout.Token })!;
        task.GetAwaiter().GetResult();
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        Check.That((bool)result.GetType().GetProperty("IsCompatible")!.GetValue(result)!, "PinnedSchemaProofFailed");
    }

    internal void CheckRuntime(string connection, int schema, string owner)
    {
        CheckSchema(connection, schema);
        bool latest = schema == 23;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var validator = Activator.CreateInstance(_runtime, true, true, true, latest, latest, latest)!;
        ((Task)_runtime.GetMethod("ValidateAsync")!.Invoke(validator, new object[] { connection, timeout.Token })!)
            .GetAwaiter().GetResult();
        ((Task)_binding.GetMethod("ValidateAsync")!.Invoke(Activator.CreateInstance(_binding),
            new object[] { connection, owner, timeout.Token })!).GetAwaiter().GetResult();
    }
}

internal static class Check
{
    internal static void That(bool condition, string code)
    {
        if (!condition)
        {
            throw new FixtureRefusal(code);
        }
    }
}

internal sealed class FixtureRefusal(string code) : Exception(code);
