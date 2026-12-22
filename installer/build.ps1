# Builds what a release holds, into the folder "artifacts": the installation wizard, and the app alone in a zip.
# Needs the .NET SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup), which GitHub's machines have too.
param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot
$app = Join-Path $root 'publish'
$out = Join-Path $root 'artifacts'
$inno = "${env:ProgramFiles(x86)}\Inno Setup 6", "$env:LOCALAPPDATA\Programs\Inno Setup 6" | Join-Path -ChildPath 'ISCC.exe' | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $inno) { throw 'Inno Setup 6 is not installed. Install it with: winget install JRSoftware.InnoSetup' }
$app, $out | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force

# One exe that needs nothing else installed.
dotnet publish "$root\src\YtDownloader.App" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:Version=$Version -o $app
if ($LASTEXITCODE) { throw 'The app could not be built.' }

& $inno /Qp "/DAppVersion=$Version" "/DAppFiles=$app" "/O$out" "$PSScriptRoot\setup.iss"
if ($LASTEXITCODE) { throw 'The installer could not be built.' }
Compress-Archive -Path "$app\*" -DestinationPath "$out\YtDownloader-v$Version-win-x64.zip"
Get-ChildItem $out | Select-Object Name, Length
