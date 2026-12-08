param([Parameter(Mandatory)][string]$PackageFolder)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Building the MSI requires Windows.' }
$root = Split-Path $PSScriptRoot
$payload = (Resolve-Path -LiteralPath $PackageFolder).Path
foreach ($file in 'Mixamp.exe','app/Mixamp.exe','LICENSE','THIRD-PARTY-NOTICES.md') {
    if (!(Test-Path -LiteralPath (Join-Path $payload $file))) { throw "Missing installer payload: $file" }
}
$version = ([xml](Get-Content -Raw "$root/Directory.Build.props")).Project.PropertyGroup.Version
$toolFolder = Join-Path $root 'artifacts/wix'
$wix = Join-Path $toolFolder 'wix.exe'
if (!(Test-Path $wix)) { dotnet tool install wix --version 6.0.2 --tool-path $toolFolder }
& $wix extension add -g WixToolset.UI.wixext/6.0.2
$licenseRtf = Join-Path $root 'artifacts/installer-license.rtf'
$licenseText = (Get-Content -Raw "$root/LICENSE").Replace('\', '\\').Replace('{', '\{').Replace('}', '\}')
$licenseText = $licenseText -replace '\r?\n', '\par '
Set-Content -LiteralPath $licenseRtf -Encoding ascii -Value ('{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\f0\fs18 ' + $licenseText + '}')
$output = Join-Path $root 'artifacts/Mixamp-win-x64.msi'
& $wix build "$root/installer/Package.wxs" -arch x64 -ext WixToolset.UI.wixext/6.0.2 -culture en-US -d "Version=$version" -d "Payload=$payload" -d "Icon=$root/launcher/mixtape.ico" -d "LicenseRtf=$licenseRtf" -o $output
Get-FileHash $output
