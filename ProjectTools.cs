using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

public sealed record FileChange(string Name, string? Content = null, string? OriginalVersion = null, Replacement[]? Replacements = null);
public sealed record Replacement(string FindText, string ReplacementText);
public sealed record ReviewedFile(string Name, string Operation, string? OriginalVersion, string ProposedVersion, string Diff);
public sealed record SetReview(string Id, DateTimeOffset ExpiresAt, string Status, ReviewedFile[] Files, string[] Written, string? RevisionOf = null, string? Reverts = null, CheckResult? Verification = null, string[]? RevisionDiffs = null, string? SupersededBy = null);
public sealed record SearchHit(string Name, int Line, string Excerpt);
public sealed record SearchPage(List<SearchHit> Matches, int FilesSkipped, bool Truncated);

public sealed partial class FileTools
{
    [McpServerTool(Name = "search_code", ReadOnly = true), Description("Find literal case-sensitive text. Optionally narrow by project directory and extension such as .rs. Returns matching lines and bounded excerpts.")]
    public Task<SearchPage> SearchCode(string query, string? directory = null, string? extension = null, CancellationToken cancellationToken = default)
        => files.Search(query, directory, extension, cancellationToken);

    [McpServerTool(Name = "propose_change_set", ReadOnly = true), Description("Stage creates with content; edits require originalVersion and either content or ordered unique replacements. To revise a pending proposal pass revisionOf: untouched files carry forward and replacements target staged text. For a revised path provide its staged hash as originalVersion. Review the new ID and run its checks.")]
    public Task<SetReview> ProposeChangeSet(FileChange[] changes, string? revisionOf = null) => files.Sets.Propose(changes, revisionOf);

    [McpServerTool(Name="propose_revert", ReadOnly=true), Description("Preview an inverse change set for an applied ID. Includes removing files it created. Later edits cause a conflict. Review and apply the returned proposal separately.")]
    public Task<SetReview> ProposeRevert(string id) => files.Sets.Revert(id);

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

internal sealed partial class ChangeSets(DemoFiles files, string store)
{
    private sealed record Entry(SetReview Review, FileChange[] Changes, string?[] Originals, CheckResult? LastCheck = null);

    private readonly object gate = new();
    private readonly SemaphoreSlim applying = new(1);

    public async Task<SetReview> Propose(FileChange[] changes, string? revisionOf = null)
    {
        Entry? parent = revisionOf == null ? null : Lookup(revisionOf);
        if (parent != null && parent.Review.Status != "Pending") throw new ArgumentException("Only pending proposals can be revised.");
        if (changes.Length is < 1 or > 20) throw new ArgumentException("Stage 1 to 20 files.");
        var merged = parent?.Changes.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deltas = new List<string>();
        foreach (var input in changes)
        {
            var change = input with { Name = input.Name.Replace('\\','/') };
            if (!seen.Add(change.Name)) throw new ArgumentException("Duplicate path.");
            merged.TryGetValue(change.Name, out var old);
            string? baseline;
            if (old == null) baseline = await Check(change);
            else
            {
                baseline = old.Content ?? throw new ArgumentException("Cannot revise a proposed removal.");
                if (change.OriginalVersion != EditPreviews.Hash(baseline)) throw new ArgumentException("Supply the staged version for " + change.Name);
            }
            string content;
            if (change.Content != null && change.Replacements == null) content = change.Content;
            else if (change.Content == null && change.Replacements is { Length: > 0 and <= 50 } replacements && baseline != null)
            {
                content = baseline;
                foreach (var patch in replacements)
                {
                    var i = content.IndexOf(patch.FindText, StringComparison.Ordinal);
                    if (patch.FindText.Length == 0 || i < 0 || content.IndexOf(patch.FindText,i+1,StringComparison.Ordinal) >= 0)
                        throw new ArgumentException("Replacement must match one unique passage: " + change.Name);
                    content = content.Remove(i,patch.FindText.Length).Insert(i,patch.ReplacementText);
                    if (content.Length > DemoFiles.MaxBytes) throw new ArgumentException("Replacement too large.");
                }
            }
            else throw new ArgumentException("Specify content or unique replacements for an existing file.");
            merged[change.Name] = new(change.Name,content,old == null ? change.OriginalVersion : old.OriginalVersion);
            if (parent != null) deltas.Add(EditPreviews.Diff(change.Name,baseline ?? "",content));
        }
        return await Stage(merged.Values.ToArray(), revisionOf, null, deltas.ToArray());
    }

    public async Task<SetReview> Revert(string id)
    {
        var source = Lookup(id);
        if (source.Review.Status != "Applied") throw new ArgumentException("Only a successfully applied set can be reverted.");
        var inverse = source.Changes.Select((c,i) => new FileChange(c.Name,source.Originals[i],c.Content == null ? null : EditPreviews.Hash(c.Content))).ToArray();
        return await Stage(inverse,null,id,[]);
    }

    private async Task<SetReview> Stage(FileChange[] changes,string? parent,string? reverts,string[] deltas)
    {
        if (changes.Length > 20 || changes.Any(c => changes.Any(other => other.Name.StartsWith(c.Name+"/",StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("Too many files or conflicting paths.");
        var reviewed = new List<ReviewedFile>();
        var originals = new List<string?>();
        int bytes = 0, diffBytes = 0;
        foreach (var change in changes)
        {
            var content = change.Content ?? "";
            int size = new UTF8Encoding(false,true).GetByteCount(content);
            if (size > DemoFiles.MaxBytes || (bytes += size) > 2 * DemoFiles.MaxBytes) throw new ArgumentException("Change set exceeds size limits.");
            var original = await Check(change);
            if (original == change.Content) throw new ArgumentException("Unchanged file: "+change.Name);
            var diff = EditPreviews.Diff(change.Name,original ?? "",content);
            if ((diffBytes += Encoding.UTF8.GetByteCount(diff)) > 128*1024) throw new ArgumentException("Change set diff exceeds 128 KiB.");
            reviewed.Add(new(change.Name,change.Content == null ? "Remove" : original == null ? "Create" : "Edit",change.OriginalVersion,EditPreviews.Hash(content),diff));
            originals.Add(original);
        }
        var review = new SetReview(Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow.AddDays(7),"Pending",reviewed.ToArray(),[],parent,reverts,null,deltas);
        await applying.WaitAsync();
        try
        {
            lock (gate)
            {
                Prune();
                var previous = parent == null ? null : Lookup(parent);
                if (previous != null && previous.Review.Status != "Pending")
                    throw new ArgumentException("Parent proposal is no longer pending.");
                Save(new(review,changes,originals.ToArray()));
                if (previous != null) Save(previous with { Review = previous.Review with { Status="Superseded", SupersededBy=review.Id } });
            }
        }
        finally { applying.Release(); }
        return review;
    }
    private async Task<string?> Check(FileChange c)
    {
        if (c.OriginalVersion == null) { files.CheckNew(c.Name); return null; }
        var content = await files.Read(c.Name);
        if (EditPreviews.Hash(content) != c.OriginalVersion) throw new ArgumentException($"Version conflict: {c.Name}");
        return content;
    }
    private Entry Lookup(string id)
    {
        if (!Guid.TryParseExact(id,"N",out _)) throw new ArgumentException("Invalid change set ID.");
        var path = Path.Combine(store,id+".json");
        if (!File.Exists(path)) throw new ArgumentException("Change set missing or expired.");
        using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
        var entry = JsonSerializer.Deserialize<Entry>(input) ?? throw new IOException("Invalid change set record.");
        if (entry.Review.ExpiresAt <= DateTimeOffset.UtcNow) throw new ArgumentException("Change set expired.");
        if (entry.Review.Status == "Applying") entry = entry with { Review = entry.Review with {Status="RecoveryRequired"} };
        return entry;
    }

    private void Prune()
    {
        Directory.CreateDirectory(store);
        foreach (var path in Directory.EnumerateFiles(store,"*.json"))
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7)) File.Delete(path);
    }

    private void Save(Entry entry)
    {
        var path = Path.Combine(store,entry.Review.Id+".json");
        var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(output,entry);
                output.Flush(true);
            }
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    public SetReview Get(string id)
    {
        var entry = Lookup(id);
        return entry.Review with { Verification = entry.LastCheck };
    }

    private static string ApprovalDigest(SetReview review) =>
        EditPreviews.Hash(JsonSerializer.Serialize(new { review.Id, review.ExpiresAt, review.Files }));

    internal void ApproveLocally(SetReview inspected)
    {
        var current = Lookup(inspected.Id).Review;
        var digest = ApprovalDigest(inspected);
        if (current.Status != "Pending" || ApprovalDigest(current) != digest)
            throw new InvalidOperationException("Revision is no longer available for approval.");
        File.WriteAllText(Path.Combine(store, current.Id + ".approval"), digest);
    }

    public async Task<SetReview> Apply(string id)
    {
        await applying.WaitAsync();
        try
        {
            Entry entry;
            lock (gate) entry = Lookup(id);
            if (entry.Review.Status != "Pending") return entry.Review;
            if (files.RequireReview)
            {
                var approval = Path.Combine(store, id + ".approval");
                if (!File.Exists(approval) || File.ReadAllText(approval) != ApprovalDigest(entry.Review))
                    throw new ModelContextProtocol.McpException("Local approval required for change set " + id + ". Ask the operator to run --approve for this workspace and revision.");
            }
            foreach (var change in entry.Changes) await Check(change);
            
            var written = new List<string>();
            SetReview Mark(string status)
            {
                var review = entry.Review with { Status = status, Written = written.ToArray() };
                lock (gate) Save(entry with { Review = review });
                return review;
            }
            Mark("Applying");
            try
            {
                files.SaveRecovery(id, new { entry.Review, entry.Originals });
                foreach (var change in entry.Changes)
                {
                    if (change.Content == null) files.RemoveReviewed(change.Name,change.OriginalVersion!);
                    else if (change.OriginalVersion == null) await files.Create(change.Name, change.Content);
                    else files.Replace(change.Name, change.OriginalVersion, change.Content);
                    written.Add(change.Name);
                    Mark("Applying");
                }
                return Mark("Applied");
            }
            catch { Mark("RecoveryRequired"); throw; }
        }
        finally { applying.Release(); }
    }
}
