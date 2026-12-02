using ModelContextProtocol.Client;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

internal static class ProtocolTest
{
    public static async Task Run(DemoFiles files)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(files);
        builder.Services.AddSingleton<EditPreviews>();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<FileTools>();
        await using var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var transport = new HttpClientTransport(new() { Endpoint = new Uri(address + "/mcp") });
            await using var client = await McpClient.CreateAsync(transport);
            var tools = await client.ListToolsAsync();
            if (!tools.Select(tool => tool.Name).Order().SequenceEqual(new[] { "apply_change_set", "apply_edit", "check_change_set", "complete_step", "create_file", "get_change_set", "get_edit_proposal", "get_next_step", "list_files", "propose_change_set", "propose_edit", "propose_replacement", "propose_revert", "read_file", "search_code", "start_workflow" }))
                throw new Exception("Unexpected discovery contract.");
            var created = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["name"] = "protocol.txt", ["content"] = "MCP round trip" });
            var read = await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["name"] = "protocol.txt" });
            var repeated = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["name"] = "protocol.txt", ["content"] = "overwrite" });
            if (created.IsError == true || read.IsError == true || repeated.IsError != true || await files.Read("protocol.txt") != "MCP round trip")
                throw new Exception("Protocol invocation checks failed.");
            var preview = await client.CallToolAsync("propose_edit", new Dictionary<string, object?> { ["name"] = "protocol.txt", ["originalContent"] = "MCP round trip", ["proposedContent"] = "Proposed change" });
            if (preview.IsError == true || await files.Read("protocol.txt") != "MCP round trip")
                throw new Exception("Preview must succeed without changing the file.");
            var target = await client.CallToolAsync("propose_replacement", new Dictionary<string, object?> {
                ["name"] = "protocol.txt", ["version"] = EditPreviews.Hash("MCP round trip"), ["findText"] = "round", ["replacement"] = "test" });
            static string ProposalId(ModelContextProtocol.Protocol.CallToolResult result)
            {
                var json = ((ModelContextProtocol.Protocol.TextContentBlock)result.Content.Single()).Text!;
                using var document = System.Text.Json.JsonDocument.Parse(json);
                return document.RootElement.EnumerateObject().Single(p => p.Name.Equals("id", StringComparison.OrdinalIgnoreCase)).Value.GetString()!;
            }
            var args = new Dictionary<string, object?> { ["proposalId"] = ProposalId(target) };
            for (int i = 0; i < 2; i++)
                if ((await client.CallToolAsync("apply_edit", args)).IsError == true) throw new Exception("Apply or replay failed.");
            args["proposalId"] = ProposalId(preview);
            if ((await client.CallToolAsync("apply_edit", args)).IsError != true || await files.Read("protocol.txt") != "MCP test trip")
                throw new Exception("Stale apply was accepted or edited content is wrong.");
            await files.Create("feature/src/main.rs", "fn main() { run(); }\n");
            var search = await client.CallToolAsync("search_code", new Dictionary<string, object?> {
                ["directory"] = "feature", ["extension"] = ".rs", ["query"] = "run()" });
            if (search.IsError == true || !((ModelContextProtocol.Protocol.TextContentBlock)search.Content.Single()).Text!.Contains("feature/src/main.rs"))
                throw new Exception("Scoped search missed the CLI.");
            async Task<string> Stage()
            {
                var original = await files.Read("feature/src/main.rs");
                var staged = await client.CallToolAsync("propose_change_set", new Dictionary<string, object?> {
                    ["changes"] = new[] {
                        new FileChange("feature/tests/dry_run.rs", "// dry run test\n"),
                        new FileChange("feature/src/main.rs", original.Replace("run();", "dry_run();"), EditPreviews.Hash(original))
                    }
                });
                return ProposalId(staged);
            }
            async Task<ModelContextProtocol.Protocol.CallToolResult> Apply(string setId) =>
                await client.CallToolAsync("apply_change_set", new Dictionary<string, object?> { ["id"] = setId });
            if (Environment.GetEnvironmentVariable("DESKTOP_MCP_CONTAINER_TESTS") == "1")
            {
                async Task<string> VerifyFile(string folder, string path, string content, string check, string expected)
                {
                    var proposal = await files.Sets.Propose([new FileChange(path, content)]);
                    var result = await client.CallToolAsync("check_change_set", new Dictionary<string, object?> {
                        ["id"] = proposal.Id, ["checkName"] = check, ["directory"] = folder });
                    var json = ((ModelContextProtocol.Protocol.TextContentBlock)result.Content.Single()).Text!;
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var fields = doc.RootElement.EnumerateObject().ToDictionary(x => x.Name,x => x.Value,StringComparer.OrdinalIgnoreCase);
                    if (fields["status"].GetString() != expected || fields["changeSetId"].GetString() != proposal.Id)
                        throw new Exception("Unexpected verification result: " + json);
                    var workflowId = Guid.NewGuid().ToString();
                    await files.StartWorkflow(workflowId,"Verify fixture",check);
                    files.Complete(workflowId,"inspect",0,"Fixture inspected",null);
                    files.Complete(workflowId,"stage",1,"Fixture staged",proposal.Id);
                    var view = files.Complete(workflowId,"verify",2,"Recorded actual check",null);
                    if (view.StepId != (expected == "Passed" ? "review" : "stage") || view.History.Last().CheckStatus != expected)
                        throw new Exception("Workflow ignored real verification result.");
                    if (files.Sets.Get(proposal.Id).Verification?.SnapshotHash != fields["snapshotHash"].GetString()) throw new Exception("Persisted verification mismatch.");
                    files.CheckNew(path);
                    return fields["diagnostics"].GetString()!;
                }
                await files.Create("verify-rust/Cargo.toml", "[package]\nname='sample'\nversion='0.1.0'\nedition='2021'\n");
                var failing = "#[test]\nfn addition() { assert_eq!(2 + 2, 5); }\n";
                await VerifyFile("verify-rust","verify-rust/src/lib.rs", failing, "cargo-test", "Failed");
                await VerifyFile("verify-rust","verify-rust/src/lib.rs","pub fn example() {}\n", "cargo-fmt", "Passed");
                var passed = await VerifyFile("verify-rust","verify-rust/src/lib.rs", failing.Replace("2, 5", "2, 4"), "cargo-test", "Passed");
                if (!passed.Contains("1 passed")) throw new Exception("Rust fixture did not execute.");
                await files.Create("verify-net/Example.csproj","<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
                await VerifyFile("verify-net","verify-net/Example.cs","public class Example {}", "dotnet-build","Passed");
                Console.WriteLine("PASS: isolated Rust failing/passing tests and .NET build over MCP; staged files stayed off disk.");
            }
            var stale = await Stage();
            files.Replace("feature/src/main.rs", EditPreviews.Hash(await files.Read("feature/src/main.rs")), "fn main() { run(); } // manual edit");
            if ((await Apply(stale)).IsError != true || files.List("feature").Contains("feature/tests/dry_run.rs"))
                throw new Exception("Conflict on final path must prevent first write.");
            var ready = await Stage();
            if ((await Apply(ready)).IsError == true || (await Apply(ready)).IsError == true ||
                !(await files.Read("feature/src/main.rs")).Contains("dry_run();") ||
                await files.Read("feature/tests/dry_run.rs") != "// dry run test\n")
                throw new Exception("Change set apply or replay failed.");
            var receipt = await client.CallToolAsync("get_change_set", new Dictionary<string, object?> { ["id"] = ready });
            if (!((ModelContextProtocol.Protocol.TextContentBlock)receipt.Content.Single()).Text!.Contains("Applied"))
                throw new Exception("Missing applied receipt.");
            Console.WriteLine("PASS: MCP search, multi-file review, conflict before first write, apply and replay.");
            Console.WriteLine("PASS: targeted proposal, apply, replay and stale-file rejection over MCP.");
            Console.WriteLine("PASS: HTTP MCP discovery, create/read invocation and overwrite tool error.");
        }
        finally { await app.StopAsync(); }
    }
}
