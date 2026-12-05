param([switch]$UseDefaultServer, [switch]$InstallOnly, [string]$RuntimePath)

$ErrorActionPreference = 'Stop'
$botRuntime = if ($RuntimePath) { $RuntimePath } else { Join-Path $env:TEMP 'the-gangs-music-bot' }
[void][System.IO.Directory]::CreateDirectory($botRuntime)
if ($PSScriptRoot -ne $botRuntime) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bot.mjs'), (Join-Path $PSScriptRoot 'package.json') -Destination $botRuntime -Force
}
Push-Location -LiteralPath $botRuntime
try {
    $node = Get-Command node.exe -ErrorAction SilentlyContinue
    $npm = Get-Command npm.cmd -ErrorAction SilentlyContinue
    $bundledNode = 'C:\Program Files\WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1123-915-0_26.1123.915.0_x64__3k8sg7r9htsxt\dependencies\node\bin\node.exe'
    $npmCli = $null
    if ($node -and $npm -and [version]((& $node.Source --version).TrimStart('v')) -ge [version]'22.12.0') {
        $nodePath = $node.Source
        $npmPath = $npm.Source
    } elseif (-not $InstallOnly -and ($node -or (Test-Path -LiteralPath $bundledNode))) {
        $nodePath = if ($node) { $node.Source } else { $bundledNode }
        $npmDirectory = Join-Path $botRuntime '.npm-runtime'
        $npmCli = Join-Path $npmDirectory 'package\bin\npm-cli.js'
        if (-not (Test-Path -LiteralPath $npmCli)) {
            Write-Host 'Downloading npm from registry.npmjs.org...'
            $archive = Join-Path $env:TEMP "discord-npm-$([guid]::NewGuid()).tgz"
            try {
                & curl.exe -fLsS 'https://registry.npmjs.org/npm/-/npm-11.7.0.tgz' -o $archive
                if ($LASTEXITCODE -ne 0) { throw 'npm download failed.' }
                [void][System.IO.Directory]::CreateDirectory($npmDirectory)
                Push-Location -LiteralPath $npmDirectory
                try {
                    & tar.exe -xf $archive
                    if ($LASTEXITCODE -ne 0) { throw 'npm extraction failed.' }
                } finally {
                    Pop-Location
                }
            } finally {
                Remove-Item -LiteralPath $archive -ErrorAction SilentlyContinue
            }
        }
    } else {
        $runtime = Join-Path $botRuntime '.node-runtime'
        $arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
        $installed = Get-ChildItem -LiteralPath $runtime -Directory -ErrorAction SilentlyContinue |
            Where-Object { (Test-Path (Join-Path $_.FullName 'node.exe')) -and (Test-Path (Join-Path $_.FullName 'npm.cmd')) } |
            Select-Object -First 1
        if (-not $installed) {
            Write-Host 'Downloading portable Node.js from nodejs.org...'
            $release = @(Invoke-RestMethod 'https://nodejs.org/dist/index.json') |
                Where-Object { $_.version -match '^v24\.' -and $_.lts -and $_.files -contains "win-$arch-zip" } |
                Select-Object -First 1
            if (-not $release) { throw 'Could not find a compatible Node.js release.' }
            $name = "node-$($release.version)-win-$arch"
            $baseUrl = "https://nodejs.org/dist/$($release.version)"
            $archive = Join-Path $env:TEMP "$name-$([guid]::NewGuid()).zip"
            try {
                & curl.exe -fLsS "$baseUrl/$name.zip" -o $archive
                if ($LASTEXITCODE -ne 0) { throw "Node.js download failed for $name." }
                $checksums = (Invoke-WebRequest "$baseUrl/SHASUMS256.txt" -UseBasicParsing).Content
                $pattern = '(?m)^([0-9a-f]{64})\s+' + [regex]::Escape("$name.zip") + '\r?$'
                $checksum = [regex]::Match($checksums, $pattern)
                if (-not $checksum.Success -or (Get-FileHash $archive).Hash -ne $checksum.Groups[1].Value) {
                    throw 'Node.js archive checksum mismatch.'
                }
                Expand-Archive -LiteralPath $archive -DestinationPath $runtime -Force
            } finally {
                Remove-Item -LiteralPath $archive -ErrorAction SilentlyContinue
            }
            $installed = Get-Item (Join-Path $runtime $name)
        }
        $nodePath = Join-Path $installed.FullName 'node.exe'
        $npmPath = Join-Path $installed.FullName 'npm.cmd'
        $env:Path = $installed.FullName + ';' + $env:Path
    }

    Write-Host 'Installing bot dependencies...'
    if ($npmCli) {
        & $nodePath $npmCli install --no-audit --no-fund
    } else {
        & $npmPath install --no-audit --no-fund
    }
    if ($LASTEXITCODE -ne 0) { throw 'Dependency installation failed.' }
    if ($InstallOnly) { return }
    $serverId = if ($UseDefaultServer) { '' } else { (Read-Host 'Discord Server ID (Enter to use the gangs)').Trim() }
    if ($serverId -and $serverId -notmatch '^\d{17,20}$') { throw 'Invalid Discord server ID.' }
    $Host.UI.RawUI.WindowTitle = 'The Gangs Music Bot - Paste token here'
    'Waiting for token' | Set-Content -LiteralPath (Join-Path $botRuntime 'launcher-status.txt')
    $secret = Read-Host 'Discord bot token (hidden)' -AsSecureString
    'Token submitted' | Set-Content -LiteralPath (Join-Path $botRuntime 'launcher-status.txt')
    $env:DISCORD_GUILD_ID = $serverId
    $env:DISCORD_TOKEN = [System.Net.NetworkCredential]::new('', $secret).Password
    $env:MUSIC_BOT_STATUS_FILE = Join-Path $botRuntime 'launcher-status.txt'
    & $nodePath bot.mjs
    if ($LASTEXITCODE -ne 0) { throw 'The bot exited with an error.' }
} finally {
    Remove-Item Env:DISCORD_TOKEN, Env:DISCORD_GUILD_ID, Env:MUSIC_BOT_STATUS_FILE -ErrorAction SilentlyContinue
    Pop-Location
}
