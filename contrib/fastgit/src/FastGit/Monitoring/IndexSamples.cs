using System.ComponentModel;

namespace FastGit;

internal sealed partial class JournalFence
{
    private IndexUnlinks? sampledIndex, sampledCommon;
    private readonly record struct Binding(FileIdentity Directory, FileIdentity Index, bool Shared);
    private enum IndexProof { None, Sampled, Named, Defer }

    // A gitfile may point at a normal directory inside this worktree.
    // In that case its index is still a potential tracked path.
    internal static bool MetadataLocation(string root, ReadOnlySpan<char> folder)
    {
        if (!folder.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        if (folder.Length == root.Length) return false;
        return folder[root.Length] != '\\' ||
            folder[..root.Length].SequenceEqual(root) && folder[root.Length..].SequenceEqual(@"\.git");
    }

    private Binding? CurrentMetadataIndex(UInt128 id)
    {
        if (_layout == null || id == 0 || Path.GetFileName(_layout.IndexPath) != "index" ||
            FileIdentity.At(_layout.GitDir) is not { } git ||
            FileIdentity.At(Path.GetDirectoryName(_layout.IndexPath)!) != git ||
            FileIdentity.Read(_volume).Volume != git.Volume) return null;

        bool shared = id != git.Id;
        string role = shared ? _layout.CommonDir : _layout.GitDir;
        var parent = new FileIdentity(git.Volume, id);
        if (shared && (_layout.GitDir == role || FileIdentity.At(role) != parent) ||
            IndexIn(parent, metadataOnly: true) is not { } file ||
            file.Volume != git.Volume || file.Id == 0 || file == parent ||
            FileIdentity.At(role) != parent) return null;
        return new(parent, file, shared);
    }

    // Directory notifications only tell us when to look. Neither a
    // notification nor another process's index hint certifies the name.
    // A change racing this open must fall outside the accepted interval.
    internal void SampleIndex(FileIdentity directory, bool shared, ReadBudget budget)
    {
        try
        {
            if (_cursor is not { } cursor || Deferred || RetryLater || !budget.CanSampleIndex ||
                Query(_volume) is not { } before || !before.Covers(cursor) ||
                CurrentMetadataIndex(directory.Id) is not { } item ||
                item.Directory != directory || item.Shared != shared ||
                Query(_volume) is not { } after || !after.Covers(before) ||
                !budget.CanSampleIndex) return;
            ref var samples = ref (shared ? ref sampledCommon : ref sampledIndex);
            if (samples?.Directory != directory) samples = new(directory);
            samples.Remember(item.Index, before, after);
        }
        catch (Exception e) when (SampleUnavailable(e)) { }
    }

    private static bool SampleUnavailable(Exception e) => e is Win32Exception or
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    // Called only for a single well-formed lifetime rejected by the
    // metadata boundary. A saved prefix can use a real local sample, but
    // cannot establish the start of an independent named replay.
    private IndexProof VerifyIndexClose(DeferredDeletes deletes, UInt128 id,
        long first, Watermark end, ReadBudget budget, bool largeRead)
    {
        try
        {
            if (budget.Expired || deletes.Count != 1 || deletes.CheckMoves || deletes.CheckRemoved ||
                CurrentMetadataIndex(id) is not { } current ||
                !deletes.IsSuccessor(current.Index, current.Directory.Volume)) return IndexProof.None;
            var samples = current.Shared ? sampledCommon : sampledIndex;
            if (samples != null && deletes.KnownMetadata(current.Directory, null, end, samples, current.Index))
                return IndexProof.Sampled;

            if (first < 0 || end.Next <= first || end.Next - first > ReFSIndexHistoryRequest.MaxBytes ||
                !largeRead && !NamedUsn.MayTry ||
                deletes.IndexReplacement(id) is not { } old || old.Born < first ||
                Query(_volume) is not { } mark || !mark.Covers(end) || mark.First > first ||
                mark.Next != end.Next || budget.Expired) return IndexProof.None;

            // Probes cannot ask for permission or read named records.
            // The full reader will have to reconstruct this entire proof.
            if (!largeRead) return IndexProof.Defer;
            if (!NamedUsn.TryGetVolumeGuid(_volume, out var guid)) return IndexProof.None;
            var began = budget.Elapsed;
            int remaining = Math.Min(ReFSIndexHistoryRequest.MaxBudgetMs,
                budget.LimitMs - (int)Math.Ceiling(began.TotalMilliseconds) - 2);
            var request = new ReFSIndexHistoryRequest(guid, current.Directory.Volume, end.Journal,
                first, end.Next, id, old.Id, current.Index.Id, old.Born, old.Placed,
                old.Unlink, old.Terminal, remaining);
            return request.Valid && NamedUsn.TryProve(request) &&
                budget.Elapsed - began < TimeSpan.FromMilliseconds(remaining) &&
                CurrentMetadataIndex(id) == current && !budget.Expired
                ? IndexProof.Named : IndexProof.None;
        }
        catch (Exception e) when (SampleUnavailable(e)) { return IndexProof.None; }
    }
}
