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
            if (!tools.Select(tool => tool.Name).Order().SequenceEqual(new[] { "apply_change_set", "apply_edit", "create_file", "get_change_set", "get_edit_proposal", "list_files", "propose_change_set", "propose_edit", "propose_replacement", "read_file", "search_code" }))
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
