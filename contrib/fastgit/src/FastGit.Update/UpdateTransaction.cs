using System.Security.Cryptography;
using static FastGit.Update.UpdateJournal;

namespace FastGit.Update;

internal static partial class UpdateTransaction
{
    internal static bool HasPendingRecovery(string root) => File.Exists(Pending(root));

    internal static UpdateResult Apply(string root, UpdatePlan plan,
        Func<string, Stream> openEntry, Action<string> setVersion)
    {
        if (HasPendingRecovery(root))
            throw new IOException("Recover the interrupted FastGit update first.");
        if (plan.Files.Length == 0) return new(false, Cleanup(root));

        try
        {
            var journal = Prepare(root, plan, openEntry);
            foreach (var slot in journal.Files) Publish(slot);
            setVersion(plan.NewVersion);
            // Earlier names are visible while later ones are published.
            // Never discard their backups if another writer intervened.
            foreach (var slot in journal.Files)
            {
                Verify(slot.New, slot.File.NewHash, slot.File.Path);
                RequireLink(slot.New, slot.Target, slot.File.Path);
            }
            File.Move(Pending(root), journal.Receipt);
        }
        catch (Exception failure)
        {
            try { Recover(root, setVersion); }
            catch (Exception rollback)
            {
                throw new IOException($"Update failed: {failure.Message} " +
                    $"Rollback is incomplete: {rollback.Message} " +
                    "Resolve the problem and retry the installer with /HOTUPDATE.", rollback);
            }
            throw;
        }
        // Only a committed update may retire services. A busy daemon must
        // never trigger rollback or prevent cleanup of unrelated backups.
        var daemon = plan.Files.FirstOrDefault(file => file.Path == UpdatePackage.Daemon);
        string? warning = daemon == null ? null : DaemonRetirement.Retire(root, daemon.NewHash);
        return new(true, CleanupReceipts(root), warning);
    }

    internal static UpdateJournal Prepare(string root, UpdatePlan plan,
        Func<string, Stream> openEntry)
    {
        var journal = UpdateJournal.Create(root, plan);
        var sources = new Dictionary<string, Slot>(StringComparer.Ordinal);
        foreach (var slot in journal.Files)
        {
            var file = slot.File;
            CreateLink(slot.Old, slot.Target);
            if (file.LinkTo is { } source)
            {
                if (!sources.TryGetValue(source, out var master) ||
                    !Installation.SameFile(master.Old, slot.Old))
                    throw new IOException($"Unexpected hard link: {file.Path}.");
                CreateLink(slot.New, master.New);
            }
            else
            {
                using var input = openEntry(file.Entry);
                using var output = new FileStream(slot.New, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                output.Flush(true);
            }
            // Keep a second name for both generations. A mapped image can
            // be replaced while it has another link, including on rollback.
            CreateLink(slot.Stage, slot.New);
            sources.Add(file.Path, slot);
        }
        foreach (var slot in journal.Files)
        {
            Verify(slot.Old, slot.File.OldHash, slot.File.Path);
            Verify(slot.New, slot.File.NewHash, slot.File.Path);
        }
        File.Move(journal.Receipt, Pending(root));
        return journal;
    }

    internal static void Publish(Slot slot) => Replace(slot, restoring: false);

    internal static UpdateResult Recover(string root, Action<string> setVersion)
    {
        if (!HasPendingRecovery(root)) return new(false, Cleanup(root));
        var journal = UpdateJournal.Read(root, Pending(root));
        bool restoreVersion = true;
        Exception? blocked = null;
        foreach (var slot in journal.Files.Reverse())
        {
            // A successful rename consumes its source. No progress counter
            // needs to be persisted between a rename and a process exit.
            if (File.Exists(slot.Stage))
            {
                restoreVersion = false;
                continue;
            }
            try
            {
                if (File.Exists(slot.Old))
                    Replace(slot, restoring: true);
                else
                {
                    Verify(slot.New, slot.File.NewHash, slot.File.Path);
                    Verify(slot.Target, slot.File.OldHash, slot.File.Path);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // One busy or externally changed file must not prevent
                // independent files from returning to their prior version.
                blocked ??= e;
            }
        }
        if (blocked != null)
            throw new IOException($"Could not finish recovery: {blocked.Message}", blocked);
        if (restoreVersion) setVersion(journal.PreviousVersion);
        File.Move(Pending(root), journal.Receipt);
        return new(true, CleanupReceipts(root));
    }

    private static void Replace(Slot slot, bool restoring)
    {
        string current = restoring ? slot.New : slot.Old;
        string source = restoring ? slot.Old : slot.Stage;
        using var oldImage = Open(slot.Old);
        using var newImage = Open(slot.New);
        Verify(oldImage, slot.File.OldHash, slot.File.Path);
        Verify(newImage, slot.File.NewHash, slot.File.Path);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                RequireLink(current, slot.Target, slot.File.Path);
                if (!restoring) RequireLink(slot.New, source, slot.File.Path);
                Rename(source, slot.Target);
                return;
            }
            catch (Exception e) when (attempt < 6 &&
                e is IOException or UnauthorizedAccessException &&
                (e.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    private static void RequireLink(string expected, string path, string name)
    {
        if (!Installation.SameFile(expected, path))
            throw new IOException($"File changed during update: {name}.");
    }

    private static FileStream Open(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static void Verify(string path, string expected, string name)
    {
        using var stream = Open(path);
        Verify(stream, expected, name);
    }

    private static void Verify(Stream stream, string expected, string name)
    {
        if (Convert.ToHexString(SHA256.HashData(stream)) != expected)
            throw new IOException($"File content changed during update: {name}.");
    }

    internal static int Cleanup(string root)
    {
        if (HasPendingRecovery(root))
            throw new IOException("Run --recover before cleaning up this update.");
        return CleanupReceipts(root);
    }

    // Cleanup cannot turn a successful commit into a failed update. Keep
    // the receipt until even the last actively mapped image can be removed.
    private static int CleanupReceipts(string root)
    {
        string directory = Path.Combine(root, DirectoryName);
        if (!Directory.Exists(directory)) return 0;
        int pending = 0;
        try
        {
            Delete(Preparing(root));
            foreach (var path in Directory.EnumerateFiles(directory, "*.journal"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
                    continue;
                try
                {
                    var journal = UpdateJournal.Read(root, path);
                    if (journal.Receipt != path) continue;
                    int before = pending;
                    foreach (var slot in journal.Files)
                    {
                        Delete(slot.Stage);
                        Delete(slot.Old);
                        Delete(slot.New);
                    }
                    if (before == pending) Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                    or InvalidDataException) { pending++; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            pending++;
        }
        return pending;

        void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pending++;
            }
        }
    }
}
