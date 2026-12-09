param([switch]$Benchmark,[switch]$SkipWindowSmoke,[string]$PackageFolder = "mixamp-win-x64")
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Join-Path $PSScriptRoot '..')
$server = $null
$pendingZip = $null
try {
    dotnet restore Mixamp.slnx --locked-mode
    dotnet build Mixamp.slnx -c Release --no-restore
    $out = Join-Path (Get-Location) 'artifacts'
    New-Item -Force -ItemType Directory $out | Out-Null
    $python = (Get-Command python -ErrorAction SilentlyContinue)
    if (!$python) { $python = Get-Command python3 }
    $server = Start-Process $python.Source -ArgumentList 'tools/mock_plex.py','--count','513','--lose-ack' -PassThru -NoNewWindow
    $ready = $false
    for ($i=0;$i -lt 50;$i++) {
        if ($server.HasExited) { throw 'Could not start isolated fixture on loopback port 32491.' }
        try {
            $reply = Invoke-RestMethod 'http://127.0.0.1:32491/identity' -Headers @{'X-Plex-Token'='fixture-only'} -TimeoutSec 1
            $ready = $reply.MediaContainer.machineIdentifier -eq 'mixamp-demo'
        } catch {}
        if ($ready) { break }
        Start-Sleep -Milliseconds 200
    }
    if (!$ready -or $server.HasExited) { throw 'Demo did not become ready.' }
    dotnet tests/bin/Release/net10.0/Checks.dll --mock
    & $python.Source tools/scenarios.py
    $folder = Join-Path $out $PackageFolder
    if ([IO.Path]::GetFileName($PackageFolder) -ne $PackageFolder -or $PackageFolder -in '.', '..', '') { throw 'Expected a package folder name inside artifacts.' }
    $payload = Join-Path $folder 'app'
    $venv = Join-Path $out 'launcher-toolchain'
    & $python.Source -m venv $venv
    $compiler = if ($IsWindows) { Join-Path $venv 'Scripts/python.exe' } else { Join-Path $venv 'bin/python' }
    & $compiler -m pip install --disable-pip-version-check ziglang==0.13.0
    New-Item -Force -ItemType Directory $folder | Out-Null
    Push-Location launcher
    try {
        & $compiler -m ziglang cc -target x86_64-windows-gnu -Os -s -municode "-Wl,--subsystem,windows" main.c icon.rc -o (Join-Path $folder 'Mixamp.exe')
    } finally { Pop-Location }
    # A previous loose-file publish leaves runtime DLLs that are now inside the executable.
    if (Test-Path -LiteralPath (Join-Path $payload 'Mixamp.exe')) { Remove-Item -LiteralPath $payload -Recurse -Force }
    dotnet publish src/Mixamp -c Release -r win-x64 --self-contained true --no-restore -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o $payload
    Copy-Item LICENSE,README.md,THIRD-PARTY-NOTICES.md,notices,docs -Destination $folder -Recurse -Force
    foreach ($name in 'Mixamp.exe','PresentationNative_cor3.dll','e_sqlite3.dll','wpfgfx_cor3.dll') {
        if (!(Test-Path (Join-Path $payload $name))) { throw "Package is missing $name" }
    }
    if ($IsWindows -and !$SkipWindowSmoke) {
        $shots = Join-Path $out 'screenshots/themes'
        $app = Start-Process (Join-Path $folder 'Mixamp.exe') -ArgumentList "--smoke-demo `"$shots`"" -PassThru
        if (!$app.WaitForExit(90000)) { $app.Kill(); throw 'Packaged WPF smoke test timed out.' }
        if ($app.ExitCode -ne 0 -or @(Get-ChildItem "$shots/*.png").Count -lt 9) {
            $failure = Join-Path $shots 'failure.txt'
            if (Test-Path $failure) { throw (Get-Content -Raw $failure) }
            throw "Packaged WPF smoke test failed (exit $($app.ExitCode))."
        }
    }
    if ($Benchmark) {
        dotnet tests/bin/Release/net10.0/Checks.dll --benchmark (Join-Path $out 'store-benchmark.json')
    }
    $zip = Join-Path $out 'Mixamp-win-x64.zip'
    $pendingZip = "$zip.$([guid]::NewGuid()).tmp"
    $archive = [System.IO.Compression.ZipFile]::Open($pendingZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $folder -Recurse -File -Force) {
            $relative = [IO.Path]::GetRelativePath($folder, $file.FullName).Replace('\','/')
            if ($relative -eq 'mock_plex.py') { continue } # Older build folders may still contain the fixture.
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, "Mixamp/$relative", [IO.Compression.CompressionLevel]::SmallestSize)
        }
    } finally { $archive.Dispose() }
    Move-Item $pendingZip $zip -Force
    Get-FileHash $zip
    if ($IsWindows) {
        & "$PSScriptRoot/package-msi.ps1" -PackageFolder $folder
        & "$PSScriptRoot/test-msi.ps1" -PackageFolder $folder
    }
} finally {
    if ($server -and !$server.HasExited) { Stop-Process -Id $server.Id }
    if ($pendingZip -and (Test-Path -LiteralPath $pendingZip)) { Remove-Item -LiteralPath $pendingZip }
    Pop-Location
}
