#if FASTGIT_CLIENT
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal static unsafe partial class NativeClient
{
    private static string CacheRoot(byte* root) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Argument(root)));

    private static volatile bool lfsUnavailable;

    [UnmanagedCallersOnly(EntryPoint = "fastgit_lfs_clean_v2")]
    public static int LfsClean(char* dllPath, char* worktree, char* relativePath, byte* record,
        int allowFill, char* mediaPath)
    {
        try
        {
            if (lfsUnavailable || (uint)allowFill > 1 || dllPath == null || worktree == null ||
                relativePath == null || record == null ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FASTGIT_BYPASS")) ||
                Environment.ProcessPath is not { } image ||
                !image.EndsWith(@"\ucrt64\bin\git-lfs.exe", StringComparison.OrdinalIgnoreCase) ||
                Git.BundleRoot(image) is not { } install ||
                !Path.Combine(install, @"ucrt64\bin\fastgit-client.dll")
                    .Equals(new string(dllPath), StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(install, ".fastgit-update", "pending"))) return 0;

            string root = new(worktree);
            string path = new string(relativePath).Replace('\\', '/');
            var bytes = new Span<byte>(record, LfsCleanCache.RecordSize);
            if (!Path.IsPathFullyQualified(root) || root[1] != ':' ||
                !LfsCleanCache.ValidPath(path) || ReadInt64LittleEndian(bytes[24..]) < 1024 * 1024)
                return 0;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (JournalFence.GetVolumeFormat(root) != "ReFS") return 0;
            string? media = mediaPath == null ? null : new string(mediaPath).Replace('/', '\\');
            if (media != null && !LfsCleanCache.ValidMedia(media, bytes[48..],
                ReadUInt64LittleEndian(bytes))) return 0;
            Git.InstallRoot = install;
            return Service.LfsClean(root, path, bytes, allowFill == 1, media);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or
            IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A busy or unavailable daemon should cost at most one probe
            // for the entire filter process.
            lfsUnavailable = true;
            return 0;
        }
        catch (Exception) { return 0; }
    }

    // Hash Git's existing mapping once, without copying the index over
    // the pipe. On Windows this uses the system SHA-256 implementation.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_index_digest_v1")]
    public static int IndexDigest(byte* data, int length, byte* digest)
    {
        try
        {
            if (data == null || digest == null || length <= 0) return 0;
            SHA256.HashData(new ReadOnlySpan<byte>(data, length),
                new Span<byte>(digest, SHA256.HashSizeInBytes));
            return 1;
        }
        catch (Exception) { return 0; }
    }

    // Git owns the publication buffers until this synchronous call
    // returns. The pipe completes or cancels its writes before then.
    private sealed class BorrowedBuffer(byte* data, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(data, length);
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle(data + elementIndex);
        }
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_begin_v2")]
    public static int CacheBegin(byte* worktree, byte* gitDir, byte* commonDir,
        byte* index, byte* version, int kind, byte* key, int keyLength, byte* reply)
    {
        if (reply == null) return 0;
        var output = new Span<byte>(reply, 48);
        output.Clear();
        byte* block = null;
        try
        {
            if (worktree == null || gitDir == null || commonDir == null ||
                index == null || version == null || (uint)keyLength > CacheProtocol.RequestLimit ||
                key == null && keyLength != 0) return 0;
            string root = CacheRoot(worktree);
            string DirectoryPath(byte* path) => Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Argument(path), root));
            var request = new CacheRequest(root, DirectoryPath(gitDir),
                DirectoryPath(commonDir), Path.GetFullPath(Argument(index), root),
                CacheProtocol.ReadVersion(new(version, CacheProtocol.VersionSize)),
                (CacheKind)kind, new ReadOnlySpan<byte>(key, keyLength).ToArray());
            var cache = Service.Begin(request, out ulong worktreeVolume);
            if (cache == null) return 0;

            // Give Git one allocation with no managed pointers. Git can
            // keep it through the native read and release it on any path.
            int size = checked(cache.Data.Length + cache.Dirty.Length);
            if (size != 0)
            {
                block = (byte*)NativeMemory.Alloc((nuint)size);
                var bytes = new Span<byte>(block, size);
                cache.Data.CopyTo(bytes);
                cache.Dirty.CopyTo(bytes[cache.Data.Length..]);
            }
            cache.Token.TryWriteBytes(output);
            WriteUInt64LittleEndian(output[16..], (ulong)block);
            WriteInt32LittleEndian(output[24..], cache.Data.Length);
            WriteInt32LittleEndian(output[28..], cache.Dirty.Length);
            WriteInt32LittleEndian(output[32..], cache.Hit ? 1 : 0);
            WriteInt32LittleEndian(output[36..], cache.Refs ? 1 : 0);
            WriteUInt64LittleEndian(output[40..], worktreeVolume);
            return 1;
        }
        catch (Exception)
        {
            NativeMemory.Free(block);
            output.Clear();
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_publish_v2")]
    public static int CachePublish(byte* worktree, byte* token, byte* data,
        int length, byte* extra, int extraLength, ulong clientNs, ulong gitNs)
    {
        try
        {
            if (worktree == null || token == null ||
                (uint)length > CacheProtocol.DataLimit || (uint)extraLength > CacheProtocol.ExtraLimit ||
                data == null && length != 0 || extra == null && extraLength != 0)
                return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            if (ticket == default) return 0;
            using var body = new BorrowedBuffer(data, length);
            using var rules = new BorrowedBuffer(extra, extraLength);
            return Service.Publish(CacheRoot(worktree), ticket, body.Memory, rules.Memory,
                new(clientNs, gitNs)) ? 1 : 0;
        }
        catch (Exception) { return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_free_v1")]
    public static void CacheFree(void* block) => NativeMemory.Free(block);
}
#endif
