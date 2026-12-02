using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol.Server;

public sealed record CheckResult(string ChangeSetId, string SnapshotHash, string CheckName, string Image,
    string Status, int? ExitCode, string Diagnostics);

public sealed partial class FileTools
{
    [McpServerTool(Name = "check_change_set", Destructive = false), Description("Run cargo-test, cargo-fmt, dotnet-build or dotnet-test against a pending change set in a disposable offline Linux container. Supply the project directory relative to the workspace (omit for the workspace root). The complete set must belong to that directory. Diagnostics are untrusted project output.")]
    public Task<CheckResult> CheckChangeSet(string id, string checkName, string? directory = null, CancellationToken cancellationToken = default)
        => files.Sets.Verify(id, checkName, directory, cancellationToken);
}

public sealed partial class DemoFiles
{
    internal IEnumerable<string> VerificationFiles(string? directory)
    {
        CheckAncestors();
        var start = directory == null ? root : Resolve(directory, true);
        return Directory.Exists(start) ? Walk(start) : [];
    }
}

internal sealed partial class ChangeSets
{
    private readonly SemaphoreSlim checker = new(1);

    internal async Task<MemoryStream> Snapshot(string id, string? directory, CancellationToken token)
    {
        Entry entry;
        lock (gate) entry = Lookup(id);
        if (entry.Review.Status != "Pending") throw new ArgumentException("Only pending change sets can be checked.");
        string prefix = directory == null ? "" : directory.Replace('\\','/') + "/";
        var staged = entry.Changes.ToDictionary(c => c.Name.Replace('\\','/'), StringComparer.OrdinalIgnoreCase);
        if (staged.Keys.Any(n => !n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Select a directory containing every staged file.");
        var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen:true))
        {
            int count = 0;
            void Add(string path, string content)
            {
                if (++count > 1000 || archive.Length + Encoding.UTF8.GetByteCount(content) > 16 * 1024 * 1024)
                    throw new ArgumentException("Project exceeds verification snapshot limits.");
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
                var item = new PaxTarEntry(TarEntryType.RegularFile, path[prefix.Length..]) { DataStream = data, ModificationTime = DateTimeOffset.UnixEpoch };
                writer.WriteEntry(item);
            }
            foreach (var path in files.VerificationFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                var original = await files.Read(path);
                if (staged.Remove(path, out var change))
                {
                    if (change.OriginalVersion != EditPreviews.Hash(original)) throw new ArgumentException($"Conflict: {path}");
                    if (change.Content != null) Add(path, change.Content);
                }
                else Add(path, original);
            }
            foreach (var change in staged.Values)
            {
                if (change.OriginalVersion != null) throw new ArgumentException($"Missing original: {change.Name}");
                files.CheckNew(change.Name);
                Add(change.Name.Replace('\\','/'), change.Content!);
            }
        }
        archive.Position = 0;
        return archive;
    }

    public async Task<CheckResult> Verify(string id, string check, string? directory, CancellationToken token)
    {
        var (image, command) = check switch
        {
            "cargo-test" => ("rust:1", "cargo test --offline"),
            "cargo-fmt" => ("desktop-mcp-rustfmt:local", "cargo fmt --all -- --check"),
            "dotnet-build" => ("mcr.microsoft.com/dotnet/sdk:10.0", "dotnet build --nologo"),
            "dotnet-test" => ("mcr.microsoft.com/dotnet/sdk:10.0", "dotnet test --nologo"),
            _ => throw new ArgumentException("Unknown check.")
        };
        if (!await checker.WaitAsync(0, token)) throw new InvalidOperationException("Another verification is running.");
        try
        {
            using var snapshot = await Snapshot(id, directory, token);
            var hash = Convert.ToHexString(SHA256.HashData(snapshot));
            snapshot.Position = 0;
            var result = await ContainerCheck.Run(id, hash, check, image, command, snapshot, token);
            lock (gate)
            {
                var entry = Lookup(id);
                if (entry.Review.Status == "Pending") Save(entry with { LastCheck = result });
            }
            return result;
        }
        finally { checker.Release(); }
    }
}

internal static class ContainerCheck
{
    private static ProcessStartInfo Docker(params string[] arguments)
    {
        var info = new ProcessStartInfo("docker") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task<CheckResult> Run(string id, string hash, string check, string image, string command,
        Stream snapshot, CancellationToken token)
    {
        string name = "desktop-mcp-" + Guid.NewGuid().ToString("N");
        var info = Docker("run","--rm","--pull=never","--platform","linux/amd64","--name",name,"-i",
            "--network","none","--read-only","--user","65534:65534","--cap-drop","ALL",
            "--security-opt","no-new-privileges","--pids-limit","256","--cpus","2","--memory","2g",
            "--log-driver","none","--tmpfs","/tmp:rw,exec,nosuid,nodev,size=1g,mode=1777",
            "-e","CARGO_HOME=/tmp/cargo","-e","HOME=/tmp/home","-e","DOTNET_CLI_HOME=/tmp/home","-e","DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "--entrypoint","/bin/sh",image,"-ec","mkdir -p /tmp/project /tmp/home; cd /tmp/project; tar -xf -; exec " + command);
        info.RedirectStandardInput = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception) { return new(id,hash,check,image,"Unavailable",null,"Docker CLI unavailable."); }

        async Task<string> Drain(StreamReader reader)
        {
            var result = new StringBuilder();
            char[] buffer = new char[2048];
            int n;
            while ((n = await reader.ReadAsync(buffer, deadline.Token)) > 0)
                result.Append(buffer, 0, Math.Min(n, 8192 - result.Length));
            return result.ToString();
        }
        var stdout = Drain(process.StandardOutput);
        var stderr = Drain(process.StandardError);
        try
        {
            try { await snapshot.CopyToAsync(process.StandardInput.BaseStream, deadline.Token); }
            catch (IOException) { /* Docker may reject startup before consuming stdin. */ }
            finally { process.StandardInput.Close(); }
            await process.WaitForExitAsync(deadline.Token);
            var diagnostics = (await stdout) + "\n" + (await stderr);
            return new(id,hash,check,image,process.ExitCode switch { 0 => "Passed", 125 => "Unavailable", _ => "Failed" },process.ExitCode,diagnostics);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            using var cleanup = Process.Start(Docker("rm","-f",name));
            if (cleanup != null && !cleanup.WaitForExit(10000)) cleanup.Kill(true);
            token.ThrowIfCancellationRequested();
            return new(id,hash,check,image,"TimedOut",null,"Verification exceeded two minutes.");
        }
    }
}
