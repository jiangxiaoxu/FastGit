using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit.Update;

// The caller holds the installation lock. Only the fixed "pending" name
// authorizes rollback. A GUID journal before or after it is cleanup-only.
internal sealed class UpdateJournal
{
    internal const string DirectoryName = ".fastgit-update";
    internal static string Pending(string root) =>
        Path.Combine(root, DirectoryName, "pending");
    internal static string Preparing(string root) =>
        Path.Combine(root, DirectoryName, "preparing");

    internal sealed record Slot(UpdateFile File, string Target, string Old,
        string New, string Stage);

    internal readonly string Receipt;
    internal readonly string PreviousVersion;
    internal readonly Slot[] Files;

    private UpdateJournal(string root, UpdateManifest manifest)
    {
        var plan = manifest.Plan;
        if (manifest.Format != 1 || manifest.Id == Guid.Empty ||
            plan?.Files is not { Length: > 0 } ||
            !Installation.IsVersion(plan.PreviousVersion) ||
            !Installation.IsVersion(plan.NewVersion) ||
            Version.Parse(plan.NewVersion) <= Version.Parse(plan.PreviousVersion))
            throw InvalidJournal();

        string prefix = Path.Combine(root, DirectoryName, manifest.Id.ToString("N"));
        Receipt = prefix + ".journal";
        PreviousVersion = plan.PreviousVersion;
        Files = new Slot[plan.Files.Length];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Files.Length; i++)
        {
            var file = plan.Files[i];
            if (file?.Path is null || !UpdatePackage.IsTargetPath(file.Path) ||
                !seen.Add(file.Path) || !IsHash(file.OldHash) ||
                !IsHash(file.NewHash) || file.OldHash == file.NewHash)
                throw InvalidJournal();
            Files[i] = new(file, Path.Combine(root, file.Path),
                $"{prefix}.{i}.old", $"{prefix}.{i}.new", $"{prefix}.{i}.stage");
        }
    }

    private static bool IsHash(string value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    private static InvalidDataException InvalidJournal() =>
        new("The FastGit update journal is invalid. No files were restored.");

    internal static UpdateJournal Create(string root, UpdatePlan plan)
    {
        var manifest = new UpdateManifest(1, Guid.NewGuid(), plan);
        var journal = new UpdateJournal(root, manifest);
        Directory.CreateDirectory(Path.Combine(root, DirectoryName));
        // No staging files exist yet. A partial write here can be
        // discarded without ever parsing an incomplete receipt.
        string preparation = Preparing(root);
        File.Delete(preparation);
        using (var stream = new FileStream(preparation, FileMode.CreateNew,
            FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest, UpdateJson.Default.UpdateManifest);
            stream.Flush(true);
        }
        File.Move(preparation, journal.Receipt);
        return journal;
    }

    internal static UpdateJournal Read(string root, string path)
    {
        using var stream = File.OpenRead(path);
        try
        {
            if (stream.Length <= 64 * 1024 &&
                JsonSerializer.Deserialize(stream, UpdateJson.Default.UpdateManifest)
                    is { } manifest)
                return new(root, manifest);
        }
        catch (JsonException) { }
        throw InvalidJournal();
    }
}

internal sealed record UpdateManifest(int Format, Guid Id, UpdatePlan Plan);

[JsonSerializable(typeof(UpdateManifest))]
internal sealed partial class UpdateJson : JsonSerializerContext;
