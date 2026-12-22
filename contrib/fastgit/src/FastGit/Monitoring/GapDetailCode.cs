namespace FastGit;

internal enum GapDetailCode : byte
{
    DirectoryCasing, RootDeletion, IncompleteDeletion, UnmatchedDeletion,
    MixedDeletion, MixedParentCount, MixedCandidate, MixedOrigin, MixedCapture,
    MixedOverlap, MixedStaged, MixedSibling, MixedSuffix,
    ParentlessDirectory, ParentlessDataChange, ParentlessLinkChange,
    UnclassifiedParentlessRecord, DeleteInGitMetadata,
    DeleteHistoryTimeLimit, DeleteHistorySpanLimit, DeleteHistoryIncomplete,
    DeleteHistoryWindowExhausted, DeleteHistoryMismatch, DeleteHistoryEmptyUnlink,
    DeleteHistoryParentChanged, DeleteHistoryDirectoryRename, DeleteHistoryChanged,
    DeleteParentInScope, DeleteParentUnavailable, NtfsUnlinkUnavailable,
    TransientUnsupportedId, TransientMixedEdits, TransientDeletionUnconfirmed,
    TransientInputUnavailable, TransientHistoryMismatch, TransientHistoryWindow,
    TransientTimeLimit, TransientSuffixChanged,
    LateLinkHistory, LateLinkParent, LateLinkIdentity, LateLinkNotifications,
    LateWriteCapture, LateWriteHistory, LateWriteIdentity, LateWriteConfirmation, LateWriteTimeLimit
}

internal static class GapDetailCodes
{
    internal static string Text(this GapDetailCode code) => code switch
    {
        GapDetailCode.DirectoryCasing => "directory casing",
        GapDetailCode.RootDeletion => "root deletion",
        GapDetailCode.IncompleteDeletion => "incomplete deletion",
        GapDetailCode.UnmatchedDeletion => "unmatched deletion",
        GapDetailCode.MixedDeletion => "mixed deletion",
        GapDetailCode.MixedParentCount => "mixed parent count",
        GapDetailCode.MixedCandidate => "mixed candidate",
        GapDetailCode.MixedOrigin => "mixed origin",
        GapDetailCode.MixedCapture => "mixed capture",
        GapDetailCode.MixedOverlap => "mixed overlap",
        GapDetailCode.MixedStaged => "mixed staged",
        GapDetailCode.MixedSibling => "mixed sibling",
        GapDetailCode.MixedSuffix => "mixed suffix",
        GapDetailCode.ParentlessDirectory => "parentless directory",
        GapDetailCode.ParentlessDataChange => "parentless data change",
        GapDetailCode.ParentlessLinkChange => "parentless link change",
        GapDetailCode.UnclassifiedParentlessRecord => "unclassified parentless record",
        GapDetailCode.DeleteInGitMetadata => "delete in Git metadata",
        GapDetailCode.DeleteHistoryTimeLimit => "delete history time limit",
        GapDetailCode.DeleteHistorySpanLimit => "delete history span limit",
        GapDetailCode.DeleteHistoryIncomplete => "delete history incomplete",
        GapDetailCode.DeleteHistoryWindowExhausted => "delete history window exhausted",
        GapDetailCode.DeleteHistoryMismatch => "delete history mismatch",
        GapDetailCode.DeleteHistoryEmptyUnlink => "delete history empty unlink",
        GapDetailCode.DeleteHistoryParentChanged => "delete history parent changed",
        GapDetailCode.DeleteHistoryDirectoryRename => "delete history directory rename",
        GapDetailCode.DeleteHistoryChanged => "delete history changed",
        GapDetailCode.DeleteParentInScope => "delete parent in scope",
        GapDetailCode.DeleteParentUnavailable => "delete parent unavailable",
        GapDetailCode.NtfsUnlinkUnavailable => "NTFS unlink unavailable",
        GapDetailCode.TransientUnsupportedId => "transient unsupported ID",
        GapDetailCode.TransientMixedEdits => "transient mixed edits",
        GapDetailCode.TransientDeletionUnconfirmed => "transient deletion unconfirmed",
        GapDetailCode.TransientInputUnavailable => "transient input unavailable",
        GapDetailCode.TransientHistoryMismatch => "transient history mismatch",
        GapDetailCode.TransientHistoryWindow => "transient history window",
        GapDetailCode.TransientTimeLimit => "transient time limit",
        GapDetailCode.TransientSuffixChanged => "transient suffix changed",
        GapDetailCode.LateLinkHistory => "late link history",
        GapDetailCode.LateLinkParent => "late link parent",
        GapDetailCode.LateLinkIdentity => "late link identity",
        GapDetailCode.LateLinkNotifications => "late link notifications",
        GapDetailCode.LateWriteCapture => "late write capture",
        GapDetailCode.LateWriteHistory => "late write history",
        GapDetailCode.LateWriteIdentity => "late write identity",
        GapDetailCode.LateWriteConfirmation => "late write confirmation",
        GapDetailCode.LateWriteTimeLimit => "late write time limit",
        _ => "other"
    };
}
