namespace FastGit;

// 缺失必须由实际打开和父目录枚举共同确认. 占用, 拒绝访问都不能当作删除.
internal readonly record struct PathProbe(bool Opened, bool Listed, long? Bytes,
    bool IsDirectory = false)
{
    private static FileSystemInfo? ListedEntry(string path)
    {
        string name = Path.GetFileName(path);
        var parent = new DirectoryInfo(Path.GetDirectoryName(path)!);
        return parent.EnumerateFileSystemInfos(name).FirstOrDefault(entry =>
            entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public static PathProbe Read(string fullPath)
    {
        long? bytes;
        try
        {
            using var file = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            bytes = RandomAccess.GetLength(file);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            bytes = null;
        }
        // Windows denies a file open on a directory. Require independent
        // evidence of the replacement before accepting Git's deletion.
        catch (UnauthorizedAccessException) when (Directory.Exists(fullPath)
            && ListedEntry(fullPath) is DirectoryInfo)
        {
            return new(false, true, null, IsDirectory: true);
        }

        string parent = Path.GetDirectoryName(fullPath)!;
        bool listed;
        try { listed = ListedEntry(fullPath) != null; }
        catch (DirectoryNotFoundException) { listed = false; }
        // Enumerating a parent replaced by a file can fail with
        // ERROR_INVALID_PARAMETER even though the child is absent.
        catch (IOException) when (!bytes.HasValue && File.Exists(parent)
            && ListedEntry(parent) is FileInfo)
        {
            listed = false;
        }
        return new(bytes.HasValue, listed, bytes);
    }

    public static PathProbe RequireMissing(string fullPath,
        bool allowDirectory = false)
    {
        PathProbe result;
        try { result = Read(fullPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UnconfirmedDeletionException($"cannot confirm deletion of {fullPath}: {e.Message}");
        }
        if (result.Opened ||
            result.Listed && !(allowDirectory && result.IsDirectory))
            throw new UnconfirmedDeletionException($"disk checks disagree with deletion of {fullPath}. Index not changed.");
        return result;
    }
}

internal sealed class UnconfirmedDeletionException(string message) : IOException(message);
