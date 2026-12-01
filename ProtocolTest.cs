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
            if (!tools.Select(tool => tool.Name).Order().SequenceEqual(new[] { "apply_edit", "create_file", "get_edit_proposal", "list_files", "propose_edit", "propose_replacement", "read_file" }))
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
            Console.WriteLine("PASS: targeted proposal, apply, replay and stale-file rejection over MCP.");
            Console.WriteLine("PASS: HTTP MCP discovery, create/read invocation and overwrite tool error.");
        }
        finally { await app.StopAsync(); }
    }
}
