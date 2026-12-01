# Connect the desktop prototype to ChatGPT privately

Recommended transport: **OpenAI Secure MCP Tunnel**. It carries MCP requests over an outbound authenticated HTTPS connection; no public desktop endpoint or inbound firewall rule is needed. The tunnel is associated with selected OpenAI organizations / ChatGPT workspaces. It is not the harness authorization system.

## Account setup

1. Open https://platform.openai.com/settings/organization/tunnels in the intended organization.
2. Confirm you can create a tunnel (Tunnels Read + Manage). Create a tunnel for this desktop demo and associate the intended ChatGPT workspace. A personal Platform organization association alone may not make it appear in a company workspace.
3. Obtain the supported Windows tunnel-client download from that page. Keep the matching release and follow its verification instructions. Supply its executable path below; nothing is installed automatically by our script.
4. Create a runtime API key whose principal has Tunnels Read + Use for the tunnel. Do not use an admin key for the running tunnel and do not paste the key into chat.

If the page or required permissions are unavailable, stop here and resolve access before choosing a fallback. Do not publish the unauthenticated file server through Funnel or another public proxy.

## Start

Terminal 1, from the repository root:

```powershell
dotnet run --project services/DesktopFilesystemMcp
```

Terminal 2, from the repository root:

```powershell
.\services\DesktopFilesystemMcp\connect-chatgpt.ps1 `
    -TunnelId 'YOUR_COMPLETE_TUNNEL_ID' `
    -TunnelClientPath 'C:\path\to\tunnel-client.exe'
```

Replace both placeholders. The script checks the local demo health endpoint, prompts for the runtime key without displaying it, and runs the tunnel in the foreground. The key is held in the process environment while the child runs, not saved to the repository or profile; the previous environment value is restored on exit. This is not encrypted credential persistence, and other processes with sufficient local permissions can inspect process environments.

Check readiness from a third terminal:

```powershell
Invoke-RestMethod 'http://127.0.0.1:5291/readyz'
```

Do not treat a started process alone as a successful connection. Keep both foreground processes running during ChatGPT discovery and calls.

## ChatGPT

In the intended ChatGPT workspace, open the custom MCP server / plugin creation settings. Under Connection choose **Tunnel**, then select the tunnel created above. Custom MCP access and tunnel access are separate permissions. If Tunnel is missing or the tunnel is not listed, check workspace association and Tunnels Use permissions rather than entering the localhost URL.

The prototype does not implement MCP OAuth. If the form offers an authentication choice, use **No authentication** for this private, access-controlled tunnel demonstration only. That describes the upstream MCP server, not anonymous public access to the tunnel. Review which people in the associated workspace can use the connection, keep tool confirmations enabled, and do not distribute it as a public plugin.

Verify the discovered tools are the file tools, including `propose_replacement` and `apply_edit`. Then ask ChatGPT to create `chatgpt-demo.txt` containing fictional notes, read it back, and list the files. Verify the new file locally under `%LOCALAPPDATA%\KyoPrep\DesktopFilesystemMcp\files`. A second create with the same name must fail without changing the contents.

This connection proves desktop tool access independently of Codex. It does not add the existing harness policy or durable approval gates. Anyone allowed to invoke this connection can request its file tools inside the fixed demo scope.

## Disconnect

Ctrl+C in the tunnel terminal cuts remote access. Ctrl+C in the server terminal stops file access. Remove the ChatGPT connection and disable/delete its Platform tunnel if the demonstration is no longer required; revoke the runtime key if it was dedicated to this demo. No Windows service or scheduled task is installed.

## References

- https://developers.openai.com/api/docs/guides/secure-mcp-tunnels
- https://github.com/openai/tunnel-client/blob/master/docs/onboarding.md
- https://developers.openai.com/api/docs/guides/custom-mcp-server

Account access, supported Windows download, workspace association and live ChatGPT tool invocation must be confirmed by the operator. Adding these instructions and launcher alone does not establish a working tunnel.
