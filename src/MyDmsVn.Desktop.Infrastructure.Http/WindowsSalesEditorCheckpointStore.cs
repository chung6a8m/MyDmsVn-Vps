using System;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using Newtonsoft.Json;

namespace MyDmsVn.Desktop.Infrastructure.Http;

public sealed class WindowsSalesEditorCheckpointStore : ISalesEditorCheckpointStore
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        MaxDepth = 12, MissingMemberHandling = MissingMemberHandling.Error,
        TypeNameHandling = TypeNameHandling.None, DateTimeZoneHandling = DateTimeZoneHandling.RoundtripKind
    };
    private readonly HttpDesktopOptions _options;

    public WindowsSalesEditorCheckpointStore(HttpDesktopOptions options) => _options = options;

    public SalesEditorCheckpoint? Load(CurrentUserDto actor)
    {
        var slot = Open(actor);
        using (slot.Lock()) return slot.Read();
    }

    public void Replace(CurrentUserDto actor, Guid? expectedStamp, SalesEditorCheckpoint next)
    {
        next.Validate();
        if (expectedStamp == next.Stamp) throw new InvalidOperationException("Sales.DraftStampReused");
        var slot = Open(actor);
        using (slot.Lock())
        {
            if (slot.Read()?.Stamp != expectedStamp) throw new InvalidOperationException("Sales.DraftChanged");
            slot.Write(next, expectedStamp.HasValue);
        }
    }

    public void Delete(CurrentUserDto actor, Guid expectedStamp)
    {
        var slot = Open(actor);
        using (slot.Lock())
        {
            if (slot.Read()?.Stamp != expectedStamp) throw new InvalidOperationException("Sales.DraftChanged");
            slot.Delete();
        }
    }

    private sealed class Envelope
    {
        [JsonProperty(Required = Required.Always)] public int Format { get; set; }
        [JsonProperty(Required = Required.Always)] public string OwnerSid { get; set; } = "";
        [JsonProperty(Required = Required.Always)] public string Origin { get; set; } = "";
        [JsonProperty(Required = Required.Always)] public int ActorId { get; set; }
        [JsonProperty(Required = Required.Always)] public string Username { get; set; } = "";
        [JsonProperty(Required = Required.Always)] public SalesEditorCheckpoint Checkpoint { get; set; } = null!;
    }

    private Slot Open(CurrentUserDto actor) => new Slot(_options.Origin, actor);

    private sealed class Slot
    {
        private readonly SecurityIdentifier _owner;
        private readonly SecurityIdentifier _system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private readonly byte[] _entropy;
        private readonly int _actorId;
        private readonly string _username;
        private readonly string _origin;
        private readonly string _file;
        private readonly string _mutexName;

        internal Slot(Uri origin, CurrentUserDto actor)
        {
            if (actor == null || actor.UserId <= 0 || string.IsNullOrEmpty(actor.Username))
                throw new InvalidOperationException("Sales.DraftActorUnavailable");
            _actorId = actor.UserId;
            _username = actor.Username;
            _origin = origin.GetLeftPart(UriPartial.Authority);
            using (var identity = WindowsIdentity.GetCurrent())
                _owner = identity.User ?? throw new InvalidOperationException("Sales.DraftOwnerUnavailable");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home))
                throw new InvalidOperationException("Sales.DraftOwnerUnavailable");
            for (var ancestor = new DirectoryInfo(home); ancestor != null; ancestor = ancestor.Parent)
                RejectReparse(ancestor.FullName);
            var app = Path.Combine(home, "MyDmsVn-Vps");
            Directory.CreateDirectory(app);
            RejectReparse(app);
            var dir = Path.Combine(app, "SalesDrafts");
            var acl = new DirectorySecurity();
            acl.SetOwner(_owner);
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { _owner, _system })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(dir, acl);
            RejectReparse(dir);
            ValidateOwner(Directory.GetAccessControl(dir));
            var binding = "MyDmsVn-Vps|sales-draft-v1|" + _owner.Value + "|" + origin.GetLeftPart(UriPartial.Authority) +
                "|" + actor.UserId.ToString(CultureInfo.InvariantCulture) + "|" + actor.Username;
            using (var sha = SHA256.Create()) _entropy = sha.ComputeHash(Utf8.GetBytes(binding));
            var key = BitConverter.ToString(_entropy).Replace("-", "");
            _file = Path.Combine(dir, key + ".draft");
            _mutexName = @"Global\MyDmsVn-Vps.SalesDraft." + key;
        }

        private static void RejectReparse(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Sales.DraftPathUnsafe");
        }

        internal SalesEditorCheckpoint? Read()
        {
            try { RejectReparse(_file); }
            catch (FileNotFoundException) { return null; }
            ValidateOwner(File.GetAccessControl(_file));
            using (var input = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length < 1 || input.Length > MaxBytes + 8192) throw new InvalidOperationException("Sales.DraftSize");
                using (var reader = new BinaryReader(input))
                {
                    var cipher = reader.ReadBytes((int)input.Length);
                    var plain = ProtectedData.Unprotect(cipher, _entropy, DataProtectionScope.CurrentUser);
                    try
                    {
                        if (plain.Length < 1 || plain.Length > MaxBytes) throw new InvalidOperationException("Sales.DraftSize");
                        var envelope = JsonConvert.DeserializeObject<Envelope>(Utf8.GetString(plain), Settings)
                            ?? throw new InvalidOperationException("Sales.DraftInvalid");
                        if (envelope.Format != 1 || envelope.OwnerSid != _owner.Value || envelope.Origin != _origin ||
                            envelope.ActorId != _actorId || envelope.Username != _username)
                            throw new InvalidOperationException("Sales.DraftBindingMismatch");
                        envelope.Checkpoint.Validate();
                        return envelope.Checkpoint;
                    }
                    // JSON conversion errors can carry the offending editor text in their messages.
                    catch (JsonException) { throw new InvalidOperationException("Sales.DraftInvalid"); }
                    catch (DecoderFallbackException) { throw new InvalidOperationException("Sales.DraftInvalid"); }
                    finally { Array.Clear(plain, 0, plain.Length); }
                }
            }
        }

        internal void Write(SalesEditorCheckpoint value, bool replacing)
        {
            var envelope = new Envelope { Format = 1, OwnerSid = _owner.Value, Origin = _origin,
                Username = _username, ActorId = _actorId, Checkpoint = value };
            var plain = Utf8.GetBytes(JsonConvert.SerializeObject(envelope, Settings));
            byte[] cipher;
            try
            {
                if (plain.Length > MaxBytes) throw new InvalidOperationException("Sales.DraftSize");
                cipher = ProtectedData.Protect(plain, _entropy, DataProtectionScope.CurrentUser);
            }
            finally { Array.Clear(plain, 0, plain.Length); }
            var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var acl = new FileSecurity();
            acl.SetOwner(_owner);
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { _owner, _system })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileSystemRights.FullControl,
                    FileShare.None, 4096, FileOptions.WriteThrough, acl))
                {
                    output.Write(cipher, 0, cipher.Length);
                    output.Flush(true);
                }
                if (replacing) File.Replace(temp, _file, null);
                else File.Move(temp, _file);
            }
            finally { File.Delete(temp); }
        }

        internal void Delete() => File.Delete(_file);
        internal IDisposable Lock()
        {
            var security = new MutexSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(_owner);
            security.AddAccessRule(new MutexAccessRule(_owner, MutexRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(_system, MutexRights.FullControl,
                AccessControlType.Allow));
            var mutex = new Mutex(false, _mutexName, out _, security);
            var acquired = false;
            try
            {
                ValidateMutexOwner(mutex.GetAccessControl());
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new InvalidOperationException("Sales.DraftWriteBusy");
                return new MutationLock(mutex);
            }
            catch
            {
                if (acquired) mutex.ReleaseMutex();
                mutex.Dispose();
                throw;
            }
        }

        private void ValidateMutexOwner(MutexSecurity acl)
        {
            if (!Equals(acl.GetOwner(typeof(SecurityIdentifier)), _owner) ||
                !acl.AreAccessRulesProtected)
                throw new InvalidOperationException("Sales.DraftMutexUnsafe");
            var ownerFull = false;
            var systemFull = false;
            var rules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier));
            foreach (MutexAccessRule rule in rules)
            {
                var owner = Equals(rule.IdentityReference, _owner);
                var system = Equals(rule.IdentityReference, _system);
                if (rule.AccessControlType != AccessControlType.Allow || (!owner && !system))
                    throw new InvalidOperationException("Sales.DraftMutexUnsafe");
                if ((rule.MutexRights & MutexRights.FullControl) != MutexRights.FullControl)
                    throw new InvalidOperationException("Sales.DraftMutexUnsafe");
                ownerFull |= owner;
                systemFull |= system;
            }
            if (!ownerFull || !systemFull)
                throw new InvalidOperationException("Sales.DraftMutexUnsafe");
        }

        private sealed class MutationLock : IDisposable
        {
            private Mutex? _mutex;
            internal MutationLock(Mutex mutex) => _mutex = mutex;
            public void Dispose()
            {
                var mutex = Interlocked.Exchange(ref _mutex, null);
                if (mutex == null) return;
                try { mutex.ReleaseMutex(); }
                finally { mutex.Dispose(); }
            }
        }

        private void ValidateOwner(FileSystemSecurity acl)
        {
            if (!Equals(acl.GetOwner(typeof(SecurityIdentifier)), _owner))
                throw new InvalidOperationException("Sales.DraftOwnerMismatch");
            if (!acl.AreAccessRulesProtected)
                throw new InvalidOperationException("Sales.DraftAclUnsafe");
            var ownerFull = false;
            var systemFull = false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var owner = Equals(rule.IdentityReference, _owner);
                var system = Equals(rule.IdentityReference, _system);
                if ((!owner && !system) || rule.AccessControlType != AccessControlType.Allow ||
                    (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
                    throw new InvalidOperationException("Sales.DraftAclUnsafe");
                ownerFull |= owner;
                systemFull |= system;
            }
            if (!ownerFull || !systemFull) throw new InvalidOperationException("Sales.DraftAclUnsafe");
        }

    }
}
