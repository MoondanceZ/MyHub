param(
    [switch]$SkipPublish,
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$projectDir = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $projectDir
$csproj = Join-Path $projectDir 'DeskHub.csproj'

if ([string]::IsNullOrWhiteSpace($Version)) {
    $tags = @(& git -C $repoRoot -c versionsort.suffix=- tag --merged HEAD --list 'v[0-9]*' --sort=-v:refname 2>$null) |
        Where-Object { $_ -match '^v\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$' }
    $latest = $tags | Select-Object -First 1
    if ($latest) {
        $Version = $latest.Trim()
    } elseif (Test-Path (Join-Path $repoRoot 'VERSION')) {
        $Version = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw -Encoding UTF8).Trim()
    } else {
        $Version = '0.0.0'
    }
}

$releaseVersion = $Version.Trim().TrimStart('v', 'V')
if ($releaseVersion -notmatch '^(?<num>\d+\.\d+\.\d+(?:\.\d+)?)(?<pre>-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version' (expected X.Y.Z, vX.Y.Z, or vX.Y.Z-rc.1)"
}
$msiVersion = $Matches['num']

$publishDir = Join-Path $projectDir "out\assistant-$releaseVersion"
if (-not $SkipPublish -or -not (Test-Path (Join-Path $publishDir 'DeskHub.exe'))) {
    Write-Host "Publishing DeskHub $releaseVersion (Native AOT, MSI $msiVersion)..."
    dotnet publish $csproj -c Release -r win-x64 -p:PublishAot=true `
        "-p:Version=$releaseVersion" `
        "-p:FileVersion=$msiVersion" `
        "-p:AssemblyVersion=$msiVersion" `
        -p:IncludeSourceRevisionInInformationalVersion=false `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

$msiPath = Join-Path $projectDir "out\DeskHub-$releaseVersion-win-x64.msi"
$wix = Get-Command wix -ErrorAction Stop
Write-Host "Building MSI: $msiPath"
& $wix.Source build `
    -arch x64 `
    -culture zh-CN `
    -ext WixToolset.UI.wixext `
    -ext WixToolset.Util.wixext `
    -d "Version=$msiVersion" `
    -d "ProjectDir=$projectDir" `
    -d "PublishDir=$publishDir" `
    -pdbtype none `
    -out $msiPath `
    (Join-Path $PSScriptRoot 'DeskHub.wxs')
if ($LASTEXITCODE -ne 0) { throw "wix build failed with exit code $LASTEXITCODE" }

$sha = [System.Security.Cryptography.SHA256]::Create()
$hash = [BitConverter]::ToString($sha.ComputeHash([System.IO.File]::ReadAllBytes($msiPath))).Replace('-', '')
$size = (Get-Item $msiPath).Length
Write-Host "Built: $msiPath ($size bytes)"
Write-Host "SHA256: $hash"
