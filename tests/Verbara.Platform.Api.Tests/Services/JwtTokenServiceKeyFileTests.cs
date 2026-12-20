using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Verbara.Platform.Api.Services;
using Microsoft.AspNetCore.DataProtection;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// How the file-based JWT signing key is written (Platform issue #448): a reader never sees a missing or partial
/// key file, concurrent first starts agree on one key, and a failed write leaves the previous file and no temporary
/// file behind.
/// </summary>
public sealed class JwtTokenServiceKeyFileTests : IDisposable
{
    private const string KeyFileName = "jwt-signing-key.xml";
    private const string LockFileName = "jwt-signing-key.xml.lock";

    private readonly string _dir = Path.Join(Path.GetTempPath(), $"jwt-keyfile-{Guid.NewGuid():N}");
    private readonly IDataProtectionProvider _dataProtection = DataProtectionProvider.Create("Verbara.Platform.Tests");

    private string KeyPath => Path.Join(_dir, KeyFileName);

    public void Dispose()
    {
        if (!Directory.Exists(_dir))
            return;
        if (!OperatingSystem.IsWindows())
            RestoreWritable(_dir);
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Constructor_ShouldAgreeOnOneKeyAndNeverFail_WhenHostsStartConcurrentlyOnAnEmptyDirectory()
    {
        const int Rounds = 20;
        const int Starters = 8;

        for (var round = 0; round < Rounds; round++)
        {
            var roundDir = Path.Join(_dir, $"round-{round}");
            using var barrier = new Barrier(Starters);

            // LongRunning: one dedicated thread per starter, so all of them reach the barrier together.
            var starters = Enumerable.Range(0, Starters).Select(_ => Task.Factory.StartNew(() =>
            {
                barrier.SignalAndWait();
                return new JwtTokenService(roundDir, _dataProtection).KeyId!;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            var all = Task.WhenAll(starters);
            Func<Task> allStarted = () => all;
            await allStarted.Should().NotThrowAsync($"no concurrent start may fail (round {round})");
            var kids = await all;
            var onDisk = new JwtTokenService(roundDir, _dataProtection).KeyId;
            kids.Should().OnlyContain(kid => kid == onDisk,
                $"every concurrent start must sign with the key on disk (round {round})");
            Directory.GetFiles(roundDir, "*.tmp").Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Constructor_ShouldWaitForTheLockAndLoadThePublishedKey_WhenAnotherHostIsCreatingIt()
    {
        Directory.CreateDirectory(_dir);
        using var published = RSA.Create(2048);
        using var aboutToConstruct = new ManualResetEventSlim();
        Task<string?> starter;

        using (new FileStream(Path.Join(_dir, LockFileName), FileMode.OpenOrCreate, FileAccess.Read, FileShare.None))
        {
            starter = Task.Factory.StartNew(() =>
            {
                aboutToConstruct.Set();
                return new JwtTokenService(_dir, _dataProtection).KeyId;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            aboutToConstruct.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

            // Bounded wait for something that must not happen: the starter finishing while the lock is held.
            (await Task.WhenAny(starter, Task.Delay(TimeSpan.FromMilliseconds(300)))) // fence-allow: GUARD-TIMEOUT — bounds the wait for a finish that must NOT happen while the lock is held; its absence is the correct path
                .Should().NotBeSameAs(starter, "a starter must wait while another host holds the key lock");

            WriteProtectedKey(KeyPath, published);
        }

        (await Task.WhenAny(starter, Task.Delay(TimeSpan.FromSeconds(15)))).Should().BeSameAs(starter); // fence-allow: GUARD-TIMEOUT — bounds the wait for the starter once the lock is released; a miss is the failure
        var startedKid = await starter;
        startedKid.Should().Be(JwtTokenService.DeriveKeyIdFromRsaInternal(published),
            "the starter must load the key the lock holder published, not create its own");
    }

    [Fact]
    public void Constructor_ShouldNeverExposeAMissingOrPartialFile_WhenMigratingALegacyKey()
    {
        const int Rounds = 50;
        Directory.CreateDirectory(_dir);
        var protector = _dataProtection.CreateProtector(JwtTokenService.DataProtectorPurposeForMigration());

        for (var round = 0; round < Rounds; round++)
        {
            using var legacy = RSA.Create(2048);
            var plaintext = Encoding.UTF8.GetBytes(legacy.ToXmlString(includePrivateParameters: true));
            var expectedKid = JwtTokenService.DeriveKeyIdFromRsaInternal(legacy);
            File.WriteAllBytes(KeyPath, plaintext);

            var bad = new ConcurrentBag<string>();
            using var stop = new ManualResetEventSlim();
            var reader = new Thread(() =>
            {
                while (!stop.IsSet)
                {
                    byte[] raw;
                    try
                    {
                        raw = File.ReadAllBytes(KeyPath);
                    }
                    catch (FileNotFoundException)
                    {
                        bad.Add("missing");
                        continue;
                    }
                    catch (IOException ex)
                    {
                        // A file truncated under the reader (EndOfStreamException) is the same defect, seen mid-read.
                        bad.Add($"torn read ({ex.GetType().Name})");
                        continue;
                    }
                    if (raw.AsSpan().SequenceEqual(plaintext))
                        continue;
                    if (ProtectedKidOrNull(protector, raw) != expectedKid)
                        bad.Add($"partial or foreign content ({raw.Length} bytes)");
                }
            });
            reader.Start();
            try
            {
                new JwtTokenService(_dir, _dataProtection).KeyId.Should().Be(expectedKid);
            }
            finally
            {
                stop.Set();
                reader.Join();
            }

            bad.Should().BeEmpty($"a reader must see the old or the new complete file, never anything else (round {round})");
        }
    }

    [Fact]
    public void Constructor_ShouldReplaceTheLegacyFile_NotRewriteItInPlace_WhenMigrating()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(_dir);
        using var legacy = RSA.Create(2048);
        var plaintext = legacy.ToXmlString(includePrivateParameters: true);
        File.WriteAllText(KeyPath, plaintext);
        var hardLink = Path.Join(_dir, "old-inode");
        RunLn(KeyPath, hardLink);

        var kid = new JwtTokenService(_dir, _dataProtection).KeyId;

        File.ReadAllText(hardLink).Should().Be(plaintext,
            "the migration must publish a new file, never write into the old one");
        File.ReadAllText(KeyPath).Should().NotContain("<RSAKeyValue>");
        kid.Should().Be(JwtTokenService.DeriveKeyIdFromRsaInternal(legacy));
        new JwtTokenService(_dir, _dataProtection).KeyId.Should().Be(kid);
    }

    [Fact]
    public void Constructor_ShouldKeepTheLegacyFileMode_WhenMigrating()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(_dir);
        using var legacy = RSA.Create(2048);
        File.WriteAllText(KeyPath, legacy.ToXmlString(includePrivateParameters: true));
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(KeyPath, OwnerOnly);

        _ = new JwtTokenService(_dir, _dataProtection);

        File.GetUnixFileMode(KeyPath).Should().Be(OwnerOnly);
        File.ReadAllText(KeyPath).Should().NotContain("<RSAKeyValue>");
    }

    [Fact]
    public void Constructor_ShouldLeaveTheLegacyKeyAndNoTemporaryFile_WhenTheMigrationCannotWrite()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(_dir);
        using var legacy = RSA.Create(2048);
        var plaintext = Encoding.UTF8.GetBytes(legacy.ToXmlString(includePrivateParameters: true));
        File.WriteAllBytes(KeyPath, plaintext);
        File.SetUnixFileMode(_dir, ReadAndSearchOnly);
        if (CanStillCreateFilesIn(_dir))
            return; // running as root: permission bits cannot make the directory unwritable

        var construct = () => new JwtTokenService(_dir, _dataProtection);

        construct.Should().Throw<Exception>("the encrypted copy cannot be published in an unwritable directory");
        RestoreWritable(_dir);
        File.ReadAllBytes(KeyPath).Should().Equal(plaintext);
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty();
        new JwtTokenService(_dir, _dataProtection).KeyId
            .Should().Be(JwtTokenService.DeriveKeyIdFromRsaInternal(legacy));
    }

    [Fact]
    public void Constructor_ShouldDeleteItsTemporaryFileAndPropagate_WhenThePublishFails()
    {
        // A non-empty directory at the key path: the temporary file is created and written, then the move fails.
        Directory.CreateDirectory(KeyPath);
        var sentinel = Path.Join(KeyPath, "sentinel");
        File.WriteAllText(sentinel, "untouched");

        var construct = () => new JwtTokenService(_dir, _dataProtection);

        construct.Should().Throw<IOException>();
        File.ReadAllText(sentinel).Should().Be("untouched");
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty("a failed publish deletes its own temporary file");
    }

    [Fact]
    public void Constructor_ShouldIgnoreALeftoverTemporaryFile_WhenStarting()
    {
        Directory.CreateDirectory(_dir);
        var leftover = Path.Join(_dir, $"{KeyFileName}.{Guid.NewGuid():N}.tmp");
        byte[] garbage = [0x3c, 0x52, 0x53, 0x41];
        File.WriteAllBytes(leftover, garbage);

        // No key file yet: the start creates one and ignores the leftover.
        var created = new JwtTokenService(_dir, _dataProtection).KeyId;
        new JwtTokenService(_dir, _dataProtection).KeyId.Should().Be(created);

        // A provisioned key next to the leftover: the start loads it.
        using var provisioned = RSA.Create(2048);
        WriteProtectedKey(KeyPath, provisioned);
        new JwtTokenService(_dir, _dataProtection).KeyId
            .Should().Be(JwtTokenService.DeriveKeyIdFromRsaInternal(provisioned));

        File.ReadAllBytes(leftover).Should().Equal(garbage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Constructor_ShouldLoadAProvisionedKey_WhenTheDirectoryIsNotWritable(bool lockFileExists)
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(_dir);
        using var provisioned = RSA.Create(2048);
        WriteProtectedKey(KeyPath, provisioned);
        if (lockFileExists)
        {
            var lockPath = Path.Join(_dir, LockFileName);
            File.WriteAllBytes(lockPath, []);
            File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        File.SetUnixFileMode(_dir, ReadAndSearchOnly);
        if (CanStillCreateFilesIn(_dir))
            return; // running as root

        var clock = Stopwatch.StartNew();
        var kid = new JwtTokenService(_dir, _dataProtection).KeyId;
        clock.Stop();

        kid.Should().Be(JwtTokenService.DeriveKeyIdFromRsaInternal(provisioned));
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "an unwritable directory is not lock contention");
    }

    [Fact]
    public void AcquireKeyLock_ShouldThrowATimeoutNamingTheLock_WhenAnotherHolderKeepsItPastTheWait()
    {
        Directory.CreateDirectory(_dir);
        var lockPath = Path.Join(_dir, LockFileName);

        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None))
        {
            var acquire = () => JwtTokenService.AcquireKeyLock(lockPath, TimeSpan.FromMilliseconds(200));

            acquire.Should().Throw<IOException>()
                .WithMessage($"Timed out after 0.2 s waiting for the JWT key lock '{lockPath}'.")
                .WithInnerException<IOException>();
        }

        using var acquired = JwtTokenService.AcquireKeyLock(lockPath, TimeSpan.FromMilliseconds(200));
        acquired.Should().NotBeNull("the lock is free once its holder lets go");
    }

    [Fact]
    public void AcquireKeyLock_ShouldReturnNullWithoutWaiting_WhenTheLockFileCannotBeCreated()
    {
        // The lock file's directory does not exist: the open fails with an IOException and no lock file appears, so
        // the caller goes on unlocked instead of waiting the whole timeout for a lock nobody holds.
        var lockPath = Path.Join(_dir, "missing", LockFileName);

        var clock = Stopwatch.StartNew();
        using var acquired = JwtTokenService.AcquireKeyLock(lockPath, TimeSpan.FromSeconds(10));
        clock.Stop();

        acquired.Should().BeNull();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "a lock file that cannot exist is not contention");
        File.Exists(lockPath).Should().BeFalse();
    }

    [Fact]
    public void PublishKeyFile_ShouldReturnFalseAndKeepTheFirstFile_WhenAKeyFileAppearedFirst()
    {
        Directory.CreateDirectory(_dir);
        byte[] first = [1, 2, 3];
        File.WriteAllBytes(KeyPath, first);

        var published = JwtTokenService.PublishKeyFile(KeyPath, [4, 5, 6], overwrite: false);

        published.Should().BeFalse("without overwrite the publish never replaces a key another process published");
        File.ReadAllBytes(KeyPath).Should().Equal(first);
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty("the losing publish deletes its temporary file");
    }

    [Fact]
    public void DeleteQuietly_ShouldSwallowTheFailure_WhenThePathIsADirectory()
    {
        // File.Delete on a directory throws UnauthorizedAccessException (EISDIR on Unix, even as root).
        var directory = Path.Join(_dir, "not-a-file");
        Directory.CreateDirectory(directory);

        var delete = () => JwtTokenService.DeleteQuietly(directory);

        delete.Should().NotThrow("a failed cleanup must never replace the exception that made the publish fail");
        Directory.Exists(directory).Should().BeTrue();
    }

    [Fact]
    public void DeleteQuietly_ShouldSwallowTheFailure_WhenAParentOfThePathIsAFile()
    {
        // A path below a regular file throws an IOException (DirectoryNotFoundException, ENOTDIR on Unix).
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(KeyPath, [7]);

        var delete = () => JwtTokenService.DeleteQuietly(Path.Join(KeyPath, "child.tmp"));

        delete.Should().NotThrow("a failed cleanup must never replace the exception that made the publish fail");
        File.ReadAllBytes(KeyPath).Should().Equal([(byte)7]);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private const UnixFileMode ReadAndSearchOnly =
        UnixFileMode.UserRead | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private void WriteProtectedKey(string path, RSA rsa)
    {
        var protector = _dataProtection.CreateProtector(JwtTokenService.DataProtectorPurposeForMigration());
        File.WriteAllBytes(path, protector.Protect(Encoding.UTF8.GetBytes(rsa.ToXmlString(includePrivateParameters: true))));
    }

    private static string? ProtectedKidOrNull(IDataProtector protector, byte[] raw)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.FromXmlString(Encoding.UTF8.GetString(protector.Unprotect(raw)));
            return JwtTokenService.DeriveKeyIdFromRsaInternal(rsa);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static bool CanStillCreateFilesIn(string dir)
    {
        var probe = Path.Join(dir, $"probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        File.Delete(probe);
        return true;
    }

    private static void RestoreWritable(string dir)
    {
        if (OperatingSystem.IsWindows())
            return;
        File.SetUnixFileMode(dir, ReadAndSearchOnly | UnixFileMode.UserWrite);
    }

    private static void RunLn(string target, string link)
    {
        using var ln = Process.Start(new ProcessStartInfo("ln", [target, link]) { UseShellExecute = false })!;
        ln.WaitForExit();
        ln.ExitCode.Should().Be(0, "the test needs a hard link to the legacy key file");
    }
}
