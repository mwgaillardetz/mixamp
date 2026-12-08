param([Parameter(Mandatory)][string]$PackageFolder,
      [string]$Installer = "$PSScriptRoot/../artifacts/Mixamp-win-x64.msi")
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $PackageFolder).Path
$msi = (Resolve-Path -LiteralPath $Installer).Path
$engine = New-Object -ComObject WindowsInstaller.Installer
$database = $engine.OpenDatabase($msi, 0)
foreach ($dialog in 'WelcomeDlg','LicenseAgreementDlg','InstallDirDlg','ProgressDlg','ExitDialog','MaintenanceWelcomeDlg') {
    $view = $database.OpenView("SELECT ``Dialog`` FROM ``Dialog`` WHERE ``Dialog`` = '$dialog'")
    $view.Execute()
    if (!$view.Fetch()) { throw "MSI is missing the setup dialog: $dialog" }
    $view.Close()
}
$view = $database.OpenView('SELECT `Action` FROM `InstallUISequence` WHERE `Action` = ''WelcomeDlg''')
$view.Execute()
if (!$view.Fetch()) { throw 'MSI does not schedule its setup wizard.' }
$view.Close()
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($engine)
$destination = Join-Path (Split-Path $msi) "msi-check-$([guid]::NewGuid())"
New-Item -ItemType Directory $destination | Out-Null
$log = Join-Path $destination 'extract.log'
# Administrative extraction verifies the cabinet without installing on the build machine.
$process = Start-Process msiexec.exe -ArgumentList @('/a', "`"$msi`"", '/qn',
    "TARGETDIR=`"$destination`"", '/l*v', "`"$log`"") -PassThru -WindowStyle Hidden
if (!$process.WaitForExit(120000)) { $process.Kill(); throw "MSI extraction timed out. See $log" }
if ($process.ExitCode -ne 0) { throw "MSI extraction failed ($($process.ExitCode)). See $log" }
$installed = @(Get-ChildItem $destination -Filter LICENSE -Recurse -File |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.DirectoryName 'app/Mixamp.exe') })
if ($installed.Count -ne 1) { throw 'MSI did not preserve the launcher/app directory structure.' }
$extracted = $installed[0].DirectoryName
$files = @(Get-ChildItem -LiteralPath $source -Recurse -File)
foreach ($file in $files) {
    $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
    $copy = Join-Path $extracted $relative
    if (!(Test-Path -LiteralPath $copy) -or (Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
        throw "MSI payload mismatch: $relative"
    }
}
Write-Host "MSI extraction verified: $($files.Count) files match the portable package."
