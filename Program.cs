using System.ComponentModel;
using System.Net;
using System.Text;
using ModelContextProtocol.Server;

if (args.Contains("--self-test"))
{
    await SelfTest.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);
// This prototype deliberately cannot be published by changing ASPNETCORE_URLS.
builder.WebHost.UseUrls("http://127.0.0.1:5290");
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";
var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "KyoPrep", "DesktopFilesystemMcp", "files");
builder.Services.AddSingleton(new DemoFiles(root));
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
Console.WriteLine($"Demo files: {root}");
await app.RunAsync();

[McpServerToolType]
public sealed class FileTools(DemoFiles files, EditPreviews previews)
{
    [McpServerTool(Name = "list_files", ReadOnly = true), Description("List up to 100 plain text files in the dedicated demo folder. Does not visit subfolders.")]
    public string[] ListFiles() => files.List();

    [McpServerTool(Name = "read_file", ReadOnly = true), Description("Read one UTF-8 .txt or .md file, limited to 32 KiB, from the dedicated demo folder.")]
    public Task<string> ReadFile([Description("A simple filename, such as notes.txt. Paths are not accepted.")] string name) => files.Read(name);

    [McpServerTool(Name = "propose_edit", ReadOnly = true), Description("Preview an edit to an existing demo text file. Supply the exact original content from read_file and the full proposed replacement. Returns a diff, hashes and an expiring preview ID. Does not edit files or grant approval.")]
    public Task<EditProposal> ProposeEdit(string name, string originalContent, string proposedContent) => previews.Propose(name, originalContent, proposedContent);

    [McpServerTool(Name = "get_edit_proposal", ReadOnly = true), Description("Retrieve a preview by ID for ten minutes after creation, and check whether its original file has changed. No write or approval is performed.")]
    public Task<EditProposal> GetEditProposal(string proposalId) => previews.Get(proposalId);

    [McpServerTool(Name = "create_file", Destructive = false), Description("Create a new UTF-8 .txt or .md file in the dedicated demo folder, limited to 32 KiB. Existing files cannot be overwritten.")]
    public async Task<string> CreateFile(string name, string content)
    {
        await files.Create(name, content);
        return $"Created {name}";
    }
}

public sealed class DemoFiles
{
    public const int MaxBytes = 32 * 1024;
    private readonly string root;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public DemoFiles(string root)
    {
        this.root = Path.GetFullPath(root);
        CheckAncestors();
        Directory.CreateDirectory(this.root);
        CheckAncestors();
    }
    private void CheckAncestors()
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Demo folder must not traverse a symbolic link or junction.");
    }
    private string Resolve(string name)
    {
        CheckAncestors();
        // A deliberately flat namespace also excludes drive paths, alternate streams and device names.
        if (string.IsNullOrEmpty(name) || name.Length > 80 ||
            !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+)*\.(txt|md)\z") ||
            new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }
                .Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Use a simple .txt or .md filename containing letters, numbers, underscores or hyphens.");
        var path = Path.Combine(root, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Links cannot be accessed.");
        return path;
    }
    public string[] List()
    {
        CheckAncestors();
        return Directory.EnumerateFiles(root).Where(path =>
        {
            try { Resolve(Path.GetFileName(path)); return true; }
            catch (ArgumentException) { return false; }
            catch (IOException) { return false; }
        }).Select(Path.GetFileName).Take(100).Order(StringComparer.OrdinalIgnoreCase).ToArray()!;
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
        if (count > MaxBytes) throw new IOException("File exceeds the 32 KiB read limit.");
        return Utf8.GetString(buffer, 0, count);
    }
    public async Task Create(string name, string content)
    {
        var path = Resolve(name);
        if (Utf8.GetByteCount(content) > MaxBytes) throw new ArgumentException("Content exceeds 32 KiB.");
        var bytes = Utf8.GetBytes(content);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes);
    }
}
