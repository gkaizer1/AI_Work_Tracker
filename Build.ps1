param([switch]$Restart)

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    dotnet build AI_Work_Tracker.slnx --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

    dotnet run --project Checks --configuration Release --no-build -- dist/preview
    if ($LASTEXITCODE -ne 0) { throw 'Checks failed' }

    $tracker = Join-Path $PSScriptRoot 'dist\Tracker\AI Work Tracker.exe'
    # Install changed server files without stopping a connected MCP host.
    dotnet publish Server --configuration Release --no-build --output dist/Server_Stage
    if ($LASTEXITCODE -ne 0) { throw 'Server publish failed' }
    $serverDir = Join-Path $PSScriptRoot 'dist\Server'
    [void][IO.Directory]::CreateDirectory($serverDir)
    foreach ($file in Get-ChildItem -LiteralPath 'dist/Server_Stage' -File) {
        $dest = Join-Path $serverDir $file.Name
        if ((Test-Path -LiteralPath $dest) -and
            (Get-FileHash -LiteralPath $dest).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) { continue }
        [IO.File]::Copy($file.FullName, "$dest.next", $true)
        if (Test-Path -LiteralPath $dest) {
            $backup = "$dest.$([Guid]::NewGuid().ToString('N')).previous"
            [IO.File]::Replace("$dest.next", $dest, $backup)
            # Existing clients may hold the old image until they disconnect.
            try { [IO.File]::Delete($backup) } catch [IO.IOException] { } catch [UnauthorizedAccessException] { }
        } else {
            [IO.File]::Move("$dest.next", $dest)
        }
    }
    if ($Restart) {
        foreach ($window in Get-Process -Name 'AI Work Tracker' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $tracker }) {
            if (-not $window.CloseMainWindow() -or -not $window.WaitForExit(7000)) {
                throw 'The tracker did not close. Publishing stopped.'
            }
        }
    }
    dotnet publish Tracker --configuration Release --no-build --output dist/Tracker
    if ($LASTEXITCODE -ne 0) { throw 'Tracker publish failed' }
    $server = (Resolve-Path -LiteralPath 'dist/Server/AIWorkTracker.Mcp.exe').Path
    $config = @"
[mcp_servers.ai_work_tracker]
command = $(ConvertTo-Json -InputObject $server -Compress)
"@
    [System.IO.File]::WriteAllText((Join-Path $PSScriptRoot 'dist/ai_work_tracker.toml'), $config)
    Write-Output $config
    if ($Restart) {
        $app = Start-Process -FilePath $tracker -PassThru
        if (-not $app.WaitForInputIdle(7000) -or $app.HasExited) { throw 'Tracker did not start.' }
    }
}
finally {
    Pop-Location
}
