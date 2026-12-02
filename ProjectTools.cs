using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

public sealed record FileChange(string Name, string Content, string? OriginalVersion = null);
public sealed record ReviewedFile(string Name, string Operation, string? OriginalVersion, string ProposedVersion, string Diff);
public sealed record SetReview(string Id, DateTimeOffset ExpiresAt, string Status, ReviewedFile[] Files, string[] Written);
public sealed record SearchHit(string Name, int Line, string Excerpt);
public sealed record SearchPage(List<SearchHit> Matches, int FilesSkipped, bool Truncated);

public sealed partial class FileTools
{
    [McpServerTool(Name = "search_code", ReadOnly = true), Description("Find literal case-sensitive text. Optionally narrow by project directory and extension such as .rs. Returns matching lines and bounded excerpts.")]
    public Task<SearchPage> SearchCode(string query, string? directory = null, string? extension = null, CancellationToken cancellationToken = default)
        => files.Search(query, directory, extension, cancellationToken);

    [McpServerTool(Name = "propose_change_set", ReadOnly = true), Description("Stage 1-20 complete UTF-8 file contents together. Omit originalVersion for a new file; for edits supply the whole-file hash from read_file. Returns a diff for each file. Show all changes for review.")]
    public Task<SetReview> ProposeChangeSet(FileChange[] changes) => files.Sets.Propose(changes);

    [McpServerTool(Name = "get_change_set", ReadOnly = true), Description("Show stored change set, diffs, status and paths written.")]
    public SetReview GetChangeSet(string id) => files.Sets.Get(id);

    [McpServerTool(Name = "apply_change_set", Destructive = true), Description("Apply the reviewed change set by ID. Checks all paths and versions first. Inspect status and written paths if interrupted.")]
    public Task<SetReview> ApplyChangeSet(string id) => files.Sets.Apply(id);
}

public sealed partial class DemoFiles
{
    internal void CheckNew(string name)
    {
        var path = Resolve(name);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"Destination already exists: {name}");
        for (var parent = Path.GetDirectoryName(path); parent != root && parent != null; parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) throw new IOException($"Parent is a file: {name}");
    }

    internal void SaveRecovery(string id, object record)
    {
        CheckAncestors();
        var directory = Directory.CreateDirectory(Path.Combine(root, ".change-recovery"));
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Invalid recovery directory.");
        using var output = new FileStream(Path.Combine(directory.FullName, id + ".json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, record);
        output.Flush(true);
    }

    internal async Task<SearchPage> Search(string query, string? directory, string? extension, CancellationToken token)
    {
        if (string.IsNullOrEmpty(query) || query.Length > 200 || query.IndexOfAny(['\r','\n']) >= 0)
            throw new ArgumentException("Supply a single-line search string of 1 to 200 characters.");
        CheckAncestors();
        var hits = new List<SearchHit>();
        int skipped = 0, scanned = 0;
        foreach (var name in Walk(directory == null ? root : Resolve(directory, directory: true)))
        {
            token.ThrowIfCancellationRequested();
            if (extension != null && !Path.GetExtension(name).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
            if (++scanned > 500) return new(hits, skipped, true);
            string content;
            try { content = await Read(name); }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException or UnauthorizedAccessException) { skipped++; continue; }
            using var reader = new StringReader(content);
            int number = 0;
            while (reader.ReadLine() is { } line)
            {
                number++;
                int index = line.IndexOf(query, StringComparison.Ordinal);
                if (index < 0) continue;
                if (hits.Count == 50) return new(hits, skipped, true);
                int start = Math.Max(0, index - 60);
                hits.Add(new(name, number, line.Substring(start, Math.Min(320, line.Length - start))));
            }
        }
        return new(hits, skipped, false);
    }
}

internal sealed partial class ChangeSets(DemoFiles files)
{
    private sealed record Entry(SetReview Review, FileChange[] Changes, string?[] Originals, CheckResult? LastCheck = null);
    private readonly Dictionary<string, Entry> entries = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim applying = new(1);

    public async Task<SetReview> Propose(FileChange[] changes)
    {
        if (changes.Length is < 1 or > 20) throw new ArgumentException("Stage 1 to 20 files.");
        var names = changes.Select(c => c.Name.Replace('\\','/')).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
            names.Any(n => names.Any(m => m.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("Conflicting paths within change set.");
        var reviewed = new List<ReviewedFile>();
        var originals = new List<string?>();
        int diffBytes = 0, totalBytes = 0;
        foreach (var change in changes)
        {
            int bytes = new UTF8Encoding(false,true).GetByteCount(change.Content);
            if (bytes > DemoFiles.MaxBytes || (totalBytes += bytes) > 2 * DemoFiles.MaxBytes)
                throw new ArgumentException("Size limit: 1 MiB per file, 2 MiB per change set.");
            string? original = await Check(change);
            if (original == change.Content) throw new ArgumentException($"Unchanged file: {change.Name}");
            string diff = EditPreviews.Diff(change.Name, original ?? "", change.Content);
            if ((diffBytes += Encoding.UTF8.GetByteCount(diff)) > 128 * 1024) throw new ArgumentException("Change set diff exceeds 128 KiB.");
            reviewed.Add(new(change.Name, original == null ? "Create" : "Edit", change.OriginalVersion, EditPreviews.Hash(change.Content), diff));
            originals.Add(original);
        }
        var review = new SetReview(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddMinutes(10), "Pending", reviewed.ToArray(), []);
        lock (gate)
        {
            foreach (var key in entries.Where(e => e.Value.Review.ExpiresAt <= DateTimeOffset.UtcNow && e.Value.Review.Status != "Applying").Select(e => e.Key).ToArray()) entries.Remove(key);
            if (entries.Count >= 20) throw new ArgumentException("Change set limit reached.");
            entries.Add(review.Id, new(review, changes, originals.ToArray()));
        }
        return review;
    }
    private async Task<string?> Check(FileChange c)
    {
        if (c.OriginalVersion == null) { files.CheckNew(c.Name); return null; }
        var content = await files.Read(c.Name);
        if (EditPreviews.Hash(content) != c.OriginalVersion) throw new ArgumentException($"Version conflict: {c.Name}");
        return content;
    }
    private Entry Lookup(string id) => entries.TryGetValue(id, out var e) && e.Review.ExpiresAt > DateTimeOffset.UtcNow
        ? e : throw new ArgumentException("Change set missing or expired.");
    public SetReview Get(string id) { lock (gate) return Lookup(id).Review; }

    public async Task<SetReview> Apply(string id)
    {
        await applying.WaitAsync();
        try
        {
            Entry entry;
            lock (gate) entry = Lookup(id);
            if (entry.Review.Status != "Pending") return entry.Review;
            foreach (var change in entry.Changes) await Check(change);
            files.SaveRecovery(id, new { entry.Review, entry.Originals });
            var written = new List<string>();
            SetReview Mark(string status)
            {
                var review = entry.Review with { Status = status, Written = written.ToArray() };
                lock (gate) entries[id] = entry with { Review = review };
                return review;
            }
            Mark("Applying");
            try
            {
                foreach (var change in entry.Changes)
                {
                    if (change.OriginalVersion == null) await files.Create(change.Name, change.Content);
                    else files.Replace(change.Name, change.OriginalVersion, change.Content);
                    written.Add(change.Name);
                }
                return Mark("Applied");
            }
            catch { Mark("RecoveryRequired"); throw; }
        }
        finally { applying.Release(); }
    }
}
