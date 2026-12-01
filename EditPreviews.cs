using System.Security.Cryptography;
using System.Text;

public sealed record EditProposal(string Id, string Name, string OriginalHash, string ProposedHash,
    DateTimeOffset ExpiresAt, string Diff, bool FileChanged = false,
    string Status = "Pending");

// Proposal content and receipts expire together.
public sealed class EditPreviews(DemoFiles files, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> proposals = new();
    private sealed record Entry(EditProposal Proposal, string Content);
    private readonly object gate = new();
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(text)));

    public async Task<EditProposal> Propose(string name, string originalContent, string proposedContent)
    {
        if (new UTF8Encoding(false, true).GetByteCount(proposedContent) > DemoFiles.MaxBytes)
            throw new ArgumentException("Proposed content exceeds 1 MiB.");
        var current = await files.Read(name);
        if (!string.Equals(current, originalContent, StringComparison.Ordinal))
            throw new ArgumentException("File differs from the supplied original content. Read it again before proposing an edit.");
        if (current == proposedContent) throw new ArgumentException("The proposal contains no changes.");
        var proposal = new EditProposal(Guid.NewGuid().ToString("N"), name, Hash(current), Hash(proposedContent),
            time.GetUtcNow().AddMinutes(10), Diff(name, current, proposedContent));
        lock (gate)
        {
            foreach (var id in proposals.Where(pair => pair.Value.Proposal.ExpiresAt <= time.GetUtcNow()).Select(pair => pair.Key).ToArray())
                proposals.Remove(id);
            if (proposals.Count >= 20) throw new ArgumentException("Preview limit reached. Wait for existing previews to expire.");
            proposals.Add(proposal.Id, new(proposal, proposedContent));
        }
        return proposal;
    }

    public async Task<EditProposal> Target(string name, string version, string findText, string replacement)
    {
        var original = await files.Read(name);
        if (Hash(original) != version) throw new ArgumentException("File changed. Read it again.");
        if (findText.Length == 0) throw new ArgumentException("Specify a nonempty passage.");
        var start = original.IndexOf(findText, StringComparison.Ordinal);
        if (start < 0 || original.IndexOf(findText, start + 1, StringComparison.Ordinal) >= 0)
            throw new ArgumentException("The passage must match exactly once. Include more context.");
        return await Propose(name, original, original.Remove(start, findText.Length).Insert(start, replacement));
    }

    private Entry Lookup(string id)
    {
        if (proposals.TryGetValue(id, out var entry) && entry.Proposal.ExpiresAt > time.GetUtcNow()) return entry;
        proposals.Remove(id);
        throw new ArgumentException("Preview not found or expired.");
    }

    public EditProposal Apply(string proposalId)
    {
        lock (gate)
        {
            var entry = Lookup(proposalId);
            var proposal = entry.Proposal;
            if (proposal.Status == "Applied") return proposal;
            files.Replace(proposal.Name, proposal.OriginalHash, entry.Content);
            var applied = proposal with { Status = "Applied" };
            proposals[proposalId] = entry with { Proposal = applied };
            return applied;
        }
    }

    public async Task<EditProposal> Get(string proposalId)
    {
        EditProposal proposal;
        lock (gate) proposal = Lookup(proposalId).Proposal;
        var expected = proposal.Status == "Applied" ? proposal.ProposedHash : proposal.OriginalHash;
        try { return proposal with { FileChanged = Hash(await files.Read(proposal.Name)) != expected }; }
        catch (IOException) { return proposal with { FileChanged = true }; }
    }

    internal static string Diff(string name, string before, string after)
    {
        static string[] Lines(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"[^\n]*\n|[^\n]+$").Select(m => m.Value).ToArray();
        var oldLines = Lines(before);
        var newLines = Lines(after);
        int prefix = 0, suffix = 0;
        while (prefix < Math.Min(oldLines.Length, newLines.Length) && oldLines[prefix] == newLines[prefix]) prefix++;
        while (suffix < Math.Min(oldLines.Length, newLines.Length) - prefix && oldLines[^(suffix+1)] == newLines[^(suffix+1)]) suffix++;
        int first = Math.Max(0, prefix - 2), context = Math.Min(2, suffix);
        int oldEnd = oldLines.Length - suffix, newEnd = newLines.Length - suffix;
        var result = new StringBuilder($"--- a/{name}\n+++ b/{name}\n@@ -{(oldLines.Length == 0 ? 0 : first+1)},{oldEnd+context-first} +{(newLines.Length == 0 ? 0 : first+1)},{newEnd+context-first} @@\n");
        void Line(char marker, string line)
        {
            result.Append(marker).Append(line);
            if (!line.EndsWith('\n')) result.Append("\n\\ No newline at end of file\n");
        }
        for (int i = first; i < prefix; i++) Line(' ', oldLines[i]);
        for (int i = prefix; i < oldEnd; i++) Line('-', oldLines[i]);
        for (int i = prefix; i < newEnd; i++) Line('+', newLines[i]);
        for (int i = 0; i < context; i++) Line(' ', oldLines[oldEnd+i]);
        var diff = result.ToString();
        if (Encoding.UTF8.GetByteCount(diff) > 96 * 1024)
            throw new ArgumentException("Diff exceeds 96 KiB. Propose a smaller change.");
        return diff;
    }
}
