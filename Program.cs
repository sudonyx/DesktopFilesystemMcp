using System.ComponentModel;
using System.Net;
using System.Text;
using ModelContextProtocol.Server;

if (args.SequenceEqual(new[] { "--self-test" }))
{
    await SelfTest.Run();
    return;
}

var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "DesktopFilesystemMcp", "files");
bool requireReview = false;
string? approve = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--require-review") requireReview = true;
    else if (args[i] == "--workspace" && i + 1 < args.Length && Path.IsPathFullyQualified(args[i+1]) && Directory.Exists(args[i+1]))
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[++i]));
    else if (args[i] == "--approve" && i + 1 < args.Length && Guid.TryParseExact(args[i+1], "N", out _))
        approve = args[++i];
    else
    {
        Console.Error.WriteLine("Usage: DesktopFilesystemMcp [--workspace <existing absolute directory>] [--require-review | --approve <change-set-id>]");
        Environment.ExitCode = 2;
        return;
    }
}
var files = new DemoFiles(root, requireReview: requireReview);
if (approve != null)
{
    var review = files.Sets.Get(approve);
    if (review.Status != "Pending") throw new InvalidOperationException("Only a pending revision can be approved.");
    Console.WriteLine($"Workspace: {root}\nRevision: {review.Id}\nExpires: {review.ExpiresAt:u}");
    foreach (var file in review.Files)
    {
        Console.WriteLine($"{file.Operation} {file.Name}");
        foreach (var line in file.Diff.Split('\n'))
            Console.WriteLine(string.Concat(line.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? $"\\u{(int)c:X4}" : c.ToString())));
    }
    Console.Write("Type APPROVE to allow this exact revision: ");
    if (Console.ReadLine() != "APPROVE") { Console.WriteLine("Cancelled."); return; }
    files.Sets.ApproveLocally(review);
    Console.WriteLine("Approved. The server can now apply this change-set ID.");
    return;
}
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:5290");
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";
Console.WriteLine($"Local review required: {requireReview}");
builder.Services.AddSingleton(files);
builder.Services.AddSingleton<EditPreviews>();
builder.Services.AddMcpServer().WithHttpTransport().WithTools<FileTools>();
var app = builder.Build();
app.Use(async (context, next) =>
{
    // Reject browser cross-origin requests and non-loopback clients. There is no public auth yet.
    if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) ||
        context.Request.Headers.ContainsKey("Origin"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next(context);
});
app.MapMcp("/mcp");
app.MapGet("/health", () => Results.Ok(new { status = "local-demo-only" }));
Console.WriteLine($"Active workspace: {root}");
await app.RunAsync();

[McpServerToolType]
public sealed partial class FileTools(DemoFiles files, EditPreviews previews)
{
    [McpServerTool(Name = "list_files", ReadOnly = true), Description("List up to 100 project-relative source, document and manifest paths recursively. Specify a relative directory to narrow the list or increase offset to page.")]
    public string[] ListFiles(string? directory = null, int offset = 0) => files.List(directory, offset);

    [McpServerTool(Name = "read_file", ReadOnly = true), Description("Read one supported UTF-8 source, document or manifest by project-relative path, up to 1 MiB. Small files default to full text. For larger files or selected lines use startLine (1-based) and optional lineCount (default 100, maximum 500). Pages include the whole-file version and nextLine. Each page contains up to 32 KiB of text.")]
    public async Task<string> ReadFile(string name, bool includeVersion = false, int? startLine = null, int? lineCount = null)
    {
        var content = await files.Read(name);
        if (startLine.HasValue || lineCount.HasValue || Encoding.UTF8.GetByteCount(content) > DemoFiles.PageBytes)
            return LinePage.Render(content, startLine ?? 1, lineCount ?? 100);
        return includeVersion ? System.Text.Json.JsonSerializer.Serialize(new { content, version = EditPreviews.Hash(content) }) : content;
    }

    [McpServerTool(Name = "apply_edit", Destructive = true, Idempotent = true), Description("Apply the exact reviewed proposal to the file. Requires its original version.")]
    public EditProposal ApplyEdit(string proposalId) { files.CheckDirectWrite(); return previews.Apply(proposalId); }

    [McpServerTool(Name = "propose_replacement", ReadOnly = true), Description("Preview replacing one unique passage. Obtain version with read_file(includeVersion=true). Show the diff for review.")]
    public Task<EditProposal> ProposeReplacement(string name, string version, string findText, string replacement) =>
        previews.Target(name, version, findText, replacement);

    [McpServerTool(Name = "propose_edit", ReadOnly = true), Description("Preview an edit to an existing workspace file. Supply the exact original content from read_file and the full proposed replacement. Returns a diff, hashes and an expiring preview ID. Does not edit files or grant approval.")]
    public Task<EditProposal> ProposeEdit(string name, string originalContent, string proposedContent) => previews.Propose(name, originalContent, proposedContent);

    [McpServerTool(Name = "get_edit_proposal", ReadOnly = true), Description("Retrieve a preview by ID for ten minutes after creation, and check whether its original file has changed. No write or approval is performed.")]
    public Task<EditProposal> GetEditProposal(string proposalId) => previews.Get(proposalId);

    [McpServerTool(Name = "create_file", Destructive = false), Description("Create a new UTF-8 source, manifest or document by relative path, creating parent directories, limited to 1 MiB. Existing files cannot be overwritten.")]
    public async Task<string> CreateFile(string name, string content)
    {
        files.CheckDirectWrite();
        await files.Create(name, content);
        return $"Created {name}";
    }
}

public sealed partial class DemoFiles
{
    public const int MaxBytes = 1024 * 1024;
    public const int PageBytes = 32 * 1024;
    private readonly string root;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal ChangeSets Sets { get; }
    internal bool RequireReview { get; }
    internal void CheckDirectWrite()
    {
        if (RequireReview) throw new ModelContextProtocol.McpException("Local review is required. Stage this file with propose_change_set and ask the operator to approve the revision.");
    }
    public DemoFiles(string root, string? testStore = null, bool requireReview = false)
    {
        RequireReview = requireReview;
        this.root = Path.GetFullPath(root);
        var workspaceKey = EditPreviews.Hash(Path.TrimEndingDirectorySeparator(this.root).ToUpperInvariant());
        Sets = new ChangeSets(this, testStore ?? ResolveChangeSetStore(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), workspaceKey));
        CheckAncestors();
        Directory.CreateDirectory(this.root);
        CheckAncestors();
    }
    internal static string ResolveChangeSetStore(string localAppData, string workspaceKey)
    {
        var relativePath = Path.Combine("DesktopFilesystemMcp", ".sets", workspaceKey);
        var destination = Path.Combine(localAppData, relativePath);
        var legacy = Path.Combine(localAppData, "KyoPrep", relativePath);
        if (!Directory.Exists(legacy)) return destination;

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            Directory.Move(legacy, destination);
        }
        catch (IOException) when (!Directory.Exists(legacy) && Directory.Exists(destination))
        {
            // Another process migrated this workspace first.
        }
        return destination;
    }

    private void CheckAncestors()
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Demo folder must not traverse a symbolic link or junction.");
    }
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".csproj", ".sln", ".slnx", ".rs", ".toml",
        ".py", ".js", ".jsx", ".ts", ".tsx", ".go", ".c", ".cpp", ".h", ".hpp",
        ".html", ".css", ".json", ".yaml", ".yml", ".xml"
    };
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "target", "node_modules" };
    private static bool ValidSegment(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[a-zA-Z0-9_-][a-zA-Z0-9 _.-]{0,99}\z") &&
        !value.EndsWith('.') && !value.EndsWith(' ') &&
        !System.Text.RegularExpressions.Regex.IsMatch(value.Split('.')[0].TrimEnd(), @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool Supported(string name) =>
        Extensions.Contains(Path.GetExtension(name)) || name.Equals("Cargo.lock", StringComparison.OrdinalIgnoreCase);

    private string Resolve(string name, bool directory = false)
    {
        CheckAncestors();
        if (string.IsNullOrEmpty(name) || name.Length > 240) throw new ArgumentException("Use a relative project path of at most 240 characters.");
        var parts = name.Replace('\\', '/').Split('/');
        var path = root;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            bool folder = directory || i < parts.Length - 1;
            if (!ValidSegment(part) || (folder ? IgnoredDirectories.Contains(part) : !Supported(part)))
                throw new ArgumentException("Unsupported project path or file type.");
            path = Path.Combine(path, part);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Links cannot be accessed.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    public string[] List(string? directory = null, int offset = 0)
    {
        if (offset < 0) throw new ArgumentException("Offset must be nonnegative.");
        CheckAncestors();
        var start = directory is null ? root : Resolve(directory, directory: true);
        return Walk(start).Skip(offset).Take(100).ToArray();
    }

    private IEnumerable<string> Walk(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var part = Path.GetFileName(path);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!ValidSegment(part) || relative.Length > 240) continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (IgnoredDirectories.Contains(part)) continue;
                foreach (var child in Walk(path)) yield return child;
            }
            else if (Supported(part)) yield return relative;
        }
    }
    public async Task<string> Read(string name)
    {
        var path = Resolve(name);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[MaxBytes + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count));
            if (read == 0) break;
            count += read;
        }
        if (count > MaxBytes) throw new IOException("File exceeds the 1 MiB file limit.");
        return Utf8.GetString(buffer, 0, count);
    }
    internal void RemoveReviewed(string name, string expectedHash)
    {
        var path = Resolve(name);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (source.Length > MaxBytes || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)) != expectedHash)
            throw new ArgumentException("Version conflict: " + name);
        File.Delete(path);
    }

    internal void Replace(string name, string expectedHash, string content)
    {
        var path = Resolve(name);
        var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (source.Length > MaxBytes || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)) != expectedHash)
            throw new ArgumentException("File changed. Read it again and review a new proposal.");
        using (var staged = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { staged.Write(Utf8.GetBytes(content)); staged.Flush(true); }
            catch { staged.Dispose(); File.Delete(temp); throw; }
        }
        try { File.Replace(temp, path, null); }
        finally { File.Delete(temp); }
    }

    public async Task Create(string name, string content)
    {
        var path = Resolve(name);
        if (Utf8.GetByteCount(content) > MaxBytes) throw new ArgumentException("Content exceeds 1 MiB.");
        var bytes = Utf8.GetBytes(content);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Resolve(name);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes);
    }
}
