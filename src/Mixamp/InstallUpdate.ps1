param([string]$Root,[int]$AppPid,[string]$Mode)
$ErrorActionPreference = 'Stop'
$stage = $PSScriptRoot
$launcher = Join-Path $Root 'Mixamp.exe'
$backup = Join-Path $stage 'backup'
$replaced = [System.Collections.Generic.List[string]]::new()
$cleanup = $true
try {
    $app = Get-Process -Id $AppPid -ErrorAction SilentlyContinue
    if ($app) { $app.WaitForExit() }
    # The desktop launcher also exits once its player process has finished.
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ($true) {
        try {
            [IO.File]::Open($launcher,'Open','Read','None').Dispose()
            break
        } catch [IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw 'Another copy of Mixamp is still open.' }
            Start-Sleep -Milliseconds 150
        }
    }
    if ($Mode -eq 'msi') {
        $package = Join-Path $stage 'update.msi'
        $installer = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -Verb RunAs -Wait -PassThru `
            -ArgumentList "/i `"$package`" /passive /norestart INSTALLFOLDER=`"$Root`""
        if ($installer.ExitCode -notin 0,3010) { throw "Windows Installer returned $($installer.ExitCode)." }
    } else {
        $source = Join-Path $stage 'Mixamp'
        foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse) {
            $relative = $file.FullName.Substring($source.Length + 1)
            $dest = Join-Path $Root $relative
            $old = Join-Path $backup $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
            if ([IO.File]::Exists($dest)) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($old)) | Out-Null
                [IO.File]::Replace($file.FullName,$dest,$old)
            } else {
                [IO.File]::Move($file.FullName,$dest)
            }
            $replaced.Add($relative)
        }
    }
    Start-Process -FilePath $launcher -WorkingDirectory $Root
} catch {
    $reason = $_.Exception.Message
    try {
        $replaced.Reverse()
        foreach ($relative in $replaced) {
            $dest = Join-Path $Root $relative
            $old = Join-Path $backup $relative
            if ([IO.File]::Exists($old)) { [IO.File]::Copy($old,$dest,$true) }
            else { [IO.File]::Delete($dest) }
        }
    } catch {
        $cleanup = $false
        $reason += " Previous files were retained in $backup."
    }
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show($reason,'Mixamp update failed') | Out-Null
    if ($cleanup) { Start-Process -FilePath $launcher -WorkingDirectory $Root }
} finally {
    if ($cleanup) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
