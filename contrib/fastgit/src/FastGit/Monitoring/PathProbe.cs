namespace FastGit;

// 缺失必须由实际打开和父目录枚举共同确认. 占用, 拒绝访问都不能当作删除.
internal readonly record struct PathProbe(bool Opened, bool Listed, long? Bytes)
{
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

        string parent = Path.GetDirectoryName(fullPath)!;
        string name = Path.GetFileName(fullPath);
        bool listed;
        try
        {
            listed = Directory.EnumerateFileSystemEntries(parent, name)
                .Any(p => Path.GetFileName(p).Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch (DirectoryNotFoundException) { listed = false; }
        return new(bytes.HasValue, listed, bytes);
    }

    public static void RequireMissing(string fullPath)
    {
        PathProbe result;
        try { result = Read(fullPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UnconfirmedDeletionException($"cannot confirm deletion of {fullPath}: {e.Message}");
        }
        if (result.Opened || result.Listed)
            throw new UnconfirmedDeletionException($"disk checks disagree with deletion of {fullPath}. Index not changed.");
    }
}

internal sealed class UnconfirmedDeletionException(string message) : IOException(message);
