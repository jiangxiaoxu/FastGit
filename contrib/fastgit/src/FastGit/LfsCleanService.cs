using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static partial class Service
{
    private static readonly Lazy<string[]> LfsBuild = new(() =>
    {
        string[] hashes = File.ReadAllLines(Git.BuildFile);
        if (hashes.Length != 4 || hashes.Any(hash =>
            hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))
            throw new IOException("Invalid FastGit build fingerprint.");
        return hashes;
    }, LazyThreadSafetyMode.PublicationOnly);

    internal static int LfsClean(string root, string path, Span<byte> record, bool allowFill,
        string? mediaPath)
    {
        Guid ticket = new(record[32..48]);
        if (!allowFill && ticket != default || (ticket == default) != (mediaPath == null)) return 0;
        _ = LfsBuild.Value;
        var reply = Exchange(root, allowFill ? ServiceCommand.LfsClean : ServiceCommand.LfsLookup,
            LfsCleanCache.Encode(path, record, mediaPath), default, out _, ticket);
        if (reply == null) return 0;
        if (ticket != default) return 1;
        if (reply.Data.Length == 16)
        {
            if (new Guid(reply.Data) == default) return 0;
            reply.Data.CopyTo(record[32..48]);
            return 2;
        }
        reply.Data.CopyTo(record[48..LfsCleanCache.RecordSize]);
        return 1;
    }

    // The daemon runs the private content-addressed copy made by
    // ServiceImage. Match the third line of the same release fingerprint
    // that both peers include in the normal build handshake.
    private static bool LfsServer(int pid) => IsImage(pid, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FastGit", "runtime", LfsBuild.Value[2], "fastgit-daemon.exe"));

    private static string LfsImage => Path.Combine(Git.InstallRoot!, @"ucrt64\bin\git-lfs.exe");

    private static bool VerifyLfsImage()
    {
        using var image = File.OpenRead(LfsImage);
        return Convert.ToHexString(SHA256.HashData(image)) == LfsBuild.Value[3];
    }

    // The service has a single consumer. Keep a successful volume and image
    // check for its lifetime, but allow transient failures to recover.
    internal sealed class LfsVerification(Func<bool> verify)
    {
        private bool verified;
        private long retryAt;

        internal bool Check(long now)
        {
            if (verified) return true;
            if (now < retryAt) return false;
            try
            {
                if (verify()) return verified = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            retryAt = now + HealthIntervalMs;
            return false;
        }
    }

    private static bool LfsClient(int pid) => IsImage(pid, LfsImage) &&
        !File.Exists(Path.Combine(Git.InstallRoot!, ".fastgit-update", "pending"));

    // Image preparation and CreateProcess can block in the OS. Never let
    // those synchronous calls extend the filter's wait for an observation.
    internal static Task<bool> StartLfsAsync(string root, CancellationToken token,
        Func<string, CancellationToken, bool> start) =>
        Task.Run(() => start(root, token), token).WaitAsync(token);

    private static bool IsImage(int pid, string expected)
    {
        const int queryLimited = 0x1000;
        using var process = OpenProcess(queryLimited, 0, pid);
        if (process.IsInvalid) return false;
        int length = expected.Length + 1;
        Span<char> image = length <= 512 ? stackalloc char[512] : new char[length];
        return QueryFullProcessImageNameW(process, 0, image, ref length) != 0 &&
            MemoryExtensions.Equals(image[..length], expected, StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(int access, int inherit, int pid);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryFullProcessImageNameW(SafeProcessHandle process,
        int flags, Span<char> image, ref int length);
}
