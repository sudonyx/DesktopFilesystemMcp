using System.Security.Cryptography;
using System.Text;

public sealed record EditProposal(string Id, string Name, string OriginalHash, string ProposedHash,
    DateTimeOffset ExpiresAt, string Diff, bool FileChanged = false,
    string Status = "PreviewOnly; no file changed and no approval granted");

// Memory only: proposals expire, are bounded and never authorize a write.
public sealed class EditPreviews(DemoFiles files, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<string, EditProposal> proposals = new();
    private readonly object gate = new();
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(text)));

    public async Task<EditProposal> Propose(string name, string originalContent, string proposedContent)
    {
        if (new UTF8Encoding(false, true).GetByteCount(proposedContent) > DemoFiles.MaxBytes)
            throw new ArgumentException("Proposed content exceeds 32 KiB.");
        var current = await files.Read(name);
        if (!string.Equals(current, originalContent, StringComparison.Ordinal))
            throw new ArgumentException("File differs from the supplied original content. Read it again before proposing an edit.");
        if (current == proposedContent) throw new ArgumentException("The proposal contains no changes.");
        var proposal = new EditProposal(Guid.NewGuid().ToString("N"), name, Hash(current), Hash(proposedContent),
            time.GetUtcNow().AddMinutes(10), Diff(name, current, proposedContent));
        lock (gate)
        {
            foreach (var id in proposals.Where(pair => pair.Value.ExpiresAt <= time.GetUtcNow()).Select(pair => pair.Key).ToArray())
                proposals.Remove(id);
            if (proposals.Count >= 20) throw new ArgumentException("Preview limit reached. Wait for existing previews to expire.");
            proposals.Add(proposal.Id, proposal);
        }
        return proposal;
    }

    public async Task<EditProposal> Get(string proposalId)
    {
        EditProposal proposal;
        lock (gate)
        {
            if (!proposals.TryGetValue(proposalId, out proposal!) || proposal.ExpiresAt <= time.GetUtcNow())
            {
                proposals.Remove(proposalId);
                throw new ArgumentException("Preview not found or expired. Propose the edit again.");
            }
        }
        try { return proposal with { FileChanged = Hash(await files.Read(proposal.Name)) != proposal.OriginalHash }; }
        catch (IOException) { return proposal with { FileChanged = true }; }
    }

    private static string Diff(string name, string before, string after)
    {
        // A bounded full-file replacement hunk avoids hiding unchanged surrounding content.
        static string[] Lines(string text) => text.Length == 0 ? [] :
            (text.EndsWith('\n') ? text[..^1] : text).Split('\n');
        var oldLines = Lines(before);
        var newLines = Lines(after);
        var result = new StringBuilder($"--- a/{name}\n+++ b/{name}\n@@ -{(oldLines.Length == 0 ? 0 : 1)},{oldLines.Length} +{(newLines.Length == 0 ? 0 : 1)},{newLines.Length} @@\n");
        static void Append(StringBuilder target, string[] lines, char prefix, string original)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                // Keep CR from CRLF lines so newline-only edits remain visible in the raw diff.
                target.Append(prefix).Append(lines[i]).Append('\n');
                if (i == lines.Length - 1 && !original.EndsWith('\n'))
                    target.Append("\\ No newline at end of file\n");
            }
        }
        Append(result, oldLines, '-', before);
        Append(result, newLines, '+', after);
        return result.ToString();
    }
}
