#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $TunnelId,
    [string] $TunnelClientPath = 'tunnel-client.exe'
)
$ErrorActionPreference = 'Stop'
if ($TunnelId -cnotmatch '^tunnel_(?:[a-z0-9]{4}_)?[a-z0-9]{32}$') {
    throw 'Use the complete tunnel ID returned by OpenAI Platform tunnel settings.'
}
$command = Get-Command $TunnelClientPath -CommandType Application -ErrorAction SilentlyContinue
if (-not $command) {
    throw 'Install the supported Windows tunnel-client download from OpenAI Platform tunnel settings, then supply its executable path with -TunnelClientPath.'
}
# Do not accept an arbitrary server URL: this launcher only connects the demo file service.
$health = Invoke-RestMethod -Uri 'http://127.0.0.1:5290/health' -TimeoutSec 5
if ($health.status -ne 'local-demo-only') {
    throw 'The desktop file MCP service is not ready. Start it in another terminal first.'
}
& $command.Source --version
if ($LASTEXITCODE -ne 0) { throw 'Could not verify tunnel-client.' }
$previousKey = $env:CONTROL_PLANE_API_KEY
try {
    $secureKey = Read-Host 'Tunnel runtime API key (Tunnels Read + Use; do not use an admin key)' -AsSecureString
    $env:CONTROL_PLANE_API_KEY = [System.Net.NetworkCredential]::new('', $secureKey).Password
    if ([string]::IsNullOrWhiteSpace($env:CONTROL_PLANE_API_KEY)) { throw 'A runtime key is required.' }
    Write-Host 'Starting the private OpenAI tunnel to the fixed demo file server. Ctrl+C disconnects it.'
    Write-Host 'Local tunnel status: http://127.0.0.1:5291/readyz'
    # Foreground process: no public inbound listener or background service is installed.
    & $command.Source run --control-plane.tunnel-id $TunnelId --mcp.server-url 'http://127.0.0.1:5290/mcp' --health.listen-addr '127.0.0.1:5291'
    if ($LASTEXITCODE -ne 0) { throw "Tunnel client exited with code $LASTEXITCODE. Check its diagnostic message." }
}
finally {
    $env:CONTROL_PLANE_API_KEY = $previousKey
    $secureKey = $null
}
