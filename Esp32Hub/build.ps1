$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
function Get-Sha256Hex([string]$filePath) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $fs = [IO.File]::OpenRead($filePath)
        try { return [BitConverter]::ToString($sha.ComputeHash($fs)).Replace('-', '') }
        finally { $fs.Dispose() }
    } finally { $sha.Dispose() }
}
$repoRoot = Split-Path -Parent $PSScriptRoot
$tags = @(& git -C $repoRoot -c versionsort.suffix=- tag --merged HEAD --list 'v[0-9]*' --sort=-v:refname 2>$null) |
    Where-Object { $_ -match '^v\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$' }
$latestTag = $tags | Select-Object -First 1
if ($latestTag) {
    $fwVersion = $latestTag.Trim().Substring(1)
} elseif (Test-Path (Join-Path $repoRoot 'VERSION')) {
    $fwVersion = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw -Encoding UTF8).Trim()
} else {
    $fwVersion = '0.0.0-dev'
}
$versionHeaderPath = Join-Path $PSScriptRoot 'S3Voice\Version.h'
$versionHeaderContent = "#pragma once`r`n#define S3VOICE_VERSION `"$fwVersion`"`r`n"
if (-not (Test-Path $versionHeaderPath) -or ((Get-Content $versionHeaderPath -Raw -Encoding UTF8) -ne $versionHeaderContent)) {
    [IO.File]::WriteAllText($versionHeaderPath, $versionHeaderContent, [Text.UTF8Encoding]::new($false))
}
Write-Output "Building S3Voice $fwVersion..."
$output = Join-Path $PSScriptRoot 'build\firmware'
$fqbn = (Get-Content .\S3Voice\sketch.yaml -Raw).Split(' ',2)[1].Trim()
& 'D:\Arduino\arduino-cli.cmd' compile --jobs 8 --fqbn "$fqbn" --output-dir "$output" "$PSScriptRoot\S3Voice"
if ($LASTEXITCODE -ne 0) { throw 'ESP32-S3 compile failed' }
$bin = Get-Item "$output\S3Voice.ino.merged.bin"
if ($bin.Length -ne 16777216) { throw 'Unexpected merged image size' }
$release = 'D:\Arduino\Firmware\S3Voice'
New-Item -ItemType Directory -Force -Path $release | Out-Null
Copy-Item -LiteralPath $bin.FullName -Destination $release -Force
$hash = Get-Sha256Hex "$release\S3Voice.ino.merged.bin"
"$hash  S3Voice.ino.merged.bin" | Set-Content "$release\SHA256SUMS.txt" -Encoding ascii
$app = Get-Item "$output\S3Voice.ino.bin"
if ($fqbn -notmatch 'PartitionScheme=app3M_fat9M_16MB' -or $app.Length -gt 0x300000) { throw 'Unexpected app0 layout' }
$merged = [IO.File]::ReadAllBytes($bin.FullName)
$appBytes = [IO.File]::ReadAllBytes($app.FullName)
$segment = New-Object byte[] $app.Length
[Array]::Copy($merged,0x10000,$segment,0,$app.Length)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    if ([BitConverter]::ToString($sha.ComputeHash($appBytes)) -ne [BitConverter]::ToString($sha.ComputeHash($segment))) {
        throw 'App image does not match the merged image at 0x10000'
    }
} finally { $sha.Dispose() }
New-Item -ItemType Directory -Force -Path "$release\Update","$release\Preview" | Out-Null
Copy-Item $app.FullName "$release\Update\S3Voice-app0-0x10000.bin" -Force
$appHash = Get-Sha256Hex "$release\Update\S3Voice-app0-0x10000.bin"
"$appHash  Update/S3Voice-app0-0x10000.bin" | Add-Content "$release\SHA256SUMS.txt" -Encoding ascii
Copy-Item .\tools\OFL-NotoSansSC.txt,.\tools\Lucide-LICENSE.txt,.\tools\ES8311-LICENSE.txt -Destination $release -Force
Copy-Item 'D:\Arduino\Sketchbook\libraries\SensorLib\LICENSE' -Destination "$release\SensorLib-LICENSE.txt" -Force
Copy-Item 'D:\Arduino\Sketchbook\libraries\GFX_Library_for_Arduino\license.txt' -Destination "$release\Arduino-GFX-LICENSE.txt" -Force
$notes = Get-Content .\README.md -Raw -Encoding utf8
$notes.Replace('simulator/index.html','Preview/S3Voice.html').Replace('simulator/','Preview/') | Set-Content "$release\README.md" -Encoding utf8
Write-Output "Verified image size: $($bin.Length). SHA256 $hash"
