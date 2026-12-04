using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.Infrastructure.Http;
using Newtonsoft.Json.Linq;
using Xunit;

namespace MyDmsVn.Desktop.Session.Tests;

public sealed class SalesDraftWindowsStoreTests
{
    private readonly string _origin = "https://draft-" + Guid.NewGuid().ToString("N") + ".example";
    private readonly CurrentUserDto _actor = new CurrentUserDto(17, "sales", "Sales");

    [Fact]
    public void Restart_retains_raw_buffers_original_version_and_exact_actor_origin()
    {
        var first = Store();
        var draft = Draft();
        first.Replace(_actor, null, draft);
        try
        {
            Assert.Null(Store(":8443").Load(_actor));
            Assert.Null(Store().Load(new CurrentUserDto(17, "SALES", "Sales")));
            Assert.Null(Store().Load(new CurrentUserDto(18, "sales", "Sales")));
            var loaded = Store().Load(new CurrentUserDto(17, "sales", "Changed Display Name"))!;
            Assert.Equal("bad-date", loaded.DateText);
            Assert.Equal("pending name", loaded.Customer.PendingText);
            Assert.Equal(4, loaded.Customer.Id);
            Assert.Equal(9, loaded.SaleId);
            Assert.Equal("original-version", loaded.OriginalVersion);
            var line = Assert.Single(loaded.Lines);
            Assert.Equal(draft.Lines[0].ClientKey, line.ClientKey);
            Assert.Equal(10, line.SaleLineId);
            Assert.Equal("1..2", line.QuantityText);
            Assert.Equal(",", line.UnitPriceText);
        }
        finally { first.Delete(_actor, draft.Stamp); }
    }

    [Fact]
    public void Two_instances_reject_stale_overwrite_and_delete_after_submission()
    {
        var first = Store();
        var second = Store();
        var draft = Draft();
        first.Replace(_actor, null, draft);
        var submitted = second.Load(_actor)!;
        submitted.Stamp = Guid.NewGuid();
        submitted.SubmittedOperationId = Guid.NewGuid();
        second.Replace(_actor, draft.Stamp, submitted);
        try
        {
            Assert.Throws<InvalidOperationException>(() => first.Replace(_actor, draft.Stamp, Draft()));
            Assert.Throws<InvalidOperationException>(() => first.Delete(_actor, draft.Stamp));
            Assert.Equal(submitted.SubmittedOperationId, first.Load(_actor)!.SubmittedOperationId);
        }
        finally { second.Delete(_actor, submitted.Stamp); }
        Assert.Null(first.Load(_actor));
    }

    [Fact]
    public void Unsupported_format_cannot_replace_checkpoint()
    {
        var first = Store();
        var draft = Draft();
        first.Replace(_actor, null, draft);
        try
        {
            var unsupported = Draft();
            unsupported.Format = 2;
            Assert.Throws<InvalidOperationException>(() => first.Replace(_actor, draft.Stamp, unsupported));
            Assert.Equal(draft.Stamp, first.Load(_actor)!.Stamp);
        }
        finally { first.Delete(_actor, draft.Stamp); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damaged_or_nonprivate_record_blocks_read_and_overwrite(bool unsafeAcl)
    {
        var first = Store();
        var draft = Draft();
        first.Replace(_actor, null, draft);
        var file = DraftFile();
        try
        {
            if (unsafeAcl)
            {
                var acl = File.GetAccessControl(file);
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.Read, AccessControlType.Allow));
                File.SetAccessControl(file, acl);
            }
            else
            {
                var cipher = File.ReadAllBytes(file);
                cipher[cipher.Length / 2] ^= 255;
                File.WriteAllBytes(file, cipher);
            }
            Assert.ThrowsAny<Exception>(() => first.Load(_actor));
            Assert.ThrowsAny<Exception>(() => first.Replace(_actor, null, Draft()));
            Assert.True(File.Exists(file));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("Format")]
    [InlineData("Username")]
    [InlineData("Origin")]
    [InlineData("OwnerSid")]
    public void Protected_but_incompatible_envelope_is_retained(string field)
    {
        var store = Store();
        var draft = Draft();
        store.Replace(_actor, null, draft);
        var path = DraftFile();
        try
        {
            var entropy = BindingHash();
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            var envelope = JObject.Parse(Encoding.UTF8.GetString(plain));
            envelope[field] = field == "Format" ? (JToken)2 : "different";
            var ciphertext = ProtectedData.Protect(Encoding.UTF8.GetBytes(envelope.ToString()), entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, ciphertext);
            Assert.Throws<InvalidOperationException>(() => store.Load(_actor));
            Assert.Throws<InvalidOperationException>(() => store.Delete(_actor, draft.Stamp));
            Assert.True(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Junction_in_slot_is_rejected_and_target_is_untouched()
    {
        var store = Store();
        Assert.Null(store.Load(_actor));
        var path = DraftFile();
        var target = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /c mklink /J \"" + path + "\" \"" + target.FullName + "\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var child = Process.Start(start)!)
            {
                Assert.True(child.WaitForExit(10000));
                Assert.Equal(0, child.ExitCode);
            }
            Assert.Throws<InvalidOperationException>(() => store.Replace(_actor, null, Draft()));
            Assert.Empty(target.GetFileSystemInfos());
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path);
            target.Delete();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Killed_writer_leaves_only_last_durable_checkpoint(bool submitted)
    {
        // Windows PowerShell runs the actual net48 assemblies in a separate owner process.
        var location = Path.GetDirectoryName(typeof(WindowsSalesEditorCheckpointStore).Assembly.Location)!;
        string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = new StringBuilder("$ErrorActionPreference='Stop';");
        foreach (var name in new[] { "Newtonsoft.Json", "MyDmsVn.Contracts", "MyDmsVn.Desktop.Application", "MyDmsVn.Desktop.Infrastructure.Http" })
            script.Append("[void][Reflection.Assembly]::LoadFrom(").Append(Quote(Path.Combine(location, name + ".dll"))).Append(");");
        var operation = Guid.NewGuid();
        script.Append("$o=[MyDmsVn.Desktop.Infrastructure.Http.HttpDesktopOptions]::new(").Append(Quote(_origin)).Append(",$null);")
            .Append("$s=[MyDmsVn.Desktop.Infrastructure.Http.WindowsSalesEditorCheckpointStore]::new($o);")
            .Append("$a=[MyDmsVn.Contracts.CurrentUserDto]::new(17,'sales','Sales');")
            .Append("$d=[MyDmsVn.Desktop.Application.SalesEditorCheckpoint]::new();")
            .Append("$d.Format=1;$d.Stamp=[Guid]::NewGuid();$d.EditorId=[Guid]::NewGuid();")
            .Append("$s.Replace($a,$null,$d);");
        if (submitted)
            script.Append("$old=$d.Stamp;$d.Stamp=[Guid]::NewGuid();$d.SubmittedOperationId=[Guid]")
                .Append(Quote(operation.ToString())).Append(";$s.Replace($a,$old,$d);");
        script.Append("[Console]::WriteLine('durable');Start-Sleep -Seconds 120");
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString())))
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using (var child = Process.Start(start)!)
        {
            try
            {
                var line = child.StandardOutput.ReadLineAsync();
                Assert.Same(line, await Task.WhenAny(line, Task.Delay(TimeSpan.FromSeconds(30))));
                Assert.Equal("durable", await line);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Assert.True(child.WaitForExit(10000));
            }
        }
        var restarted = Store();
        var recovered = restarted.Load(_actor)!;
        try { Assert.Equal(submitted ? operation : (Guid?)null, recovered.SubmittedOperationId); }
        finally { restarted.Delete(_actor, recovered.Stamp); }
    }

    private byte[] BindingHash()
    {
        using (var identity = WindowsIdentity.GetCurrent())
        using (var sha = SHA256.Create())
        {
            var input = "MyDmsVn-Vps|sales-draft-v1|" + identity.User!.Value + "|" + _origin + "|17|sales";
            return sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        }
    }

    private string DraftFile() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyDmsVn-Vps", "SalesDrafts", BitConverter.ToString(BindingHash()).Replace("-", "") + ".draft");

    private WindowsSalesEditorCheckpointStore Store(string port = "") =>
        new WindowsSalesEditorCheckpointStore(new HttpDesktopOptions(_origin + port));

    private static SalesEditorCheckpoint Draft() => new SalesEditorCheckpoint
    {
        Format = 1, Stamp = Guid.NewGuid(), EditorId = Guid.NewGuid(), SaleId = 9,
        OriginalVersion = "original-version", SaleDate = DateTime.Today, DateText = "bad-date",
        Customer = new SalesDraftLookup { Id = 4, PendingText = "pending name" },
        Lines = new[] { new SalesDraftLine { SaleLineId = 10, ClientKey = Guid.NewGuid(), QuantityText = "1..2", UnitPriceText = "," } }
    };
}
