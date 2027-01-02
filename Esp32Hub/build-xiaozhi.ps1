param([switch]$Original, [switch]$Tests)
$ErrorActionPreference='Stop'
$py="$env:LOCALAPPDATA\Programs\Python\Python310\python.exe"
$idf='D:\Arduino\IDF'
$env:IDF_PATH="$idf\esp-idf"
$env:IDF_TOOLS_PATH="$idf\tools"
$env:IDF_COMPONENT_CACHE_PATH="$idf\cache"
$env:TMP="$idf\tmp"
$env:TEMP=$env:TMP
$env:PIP_CACHE_DIR="$idf\pip"
$env:PYTHONUTF8='1'
$env:PATH="$(Split-Path $py);$(Split-Path $py)\Scripts;$env:PATH"

$env:CCACHE_DIR="$idf\ccache"
$env:PYTHONUNBUFFERED="1"
Push-Location "$PSScriptRoot\xiaozhi"
try {
    $vars = & $py "$env:IDF_PATH\tools\idf_tools.py" export --format key-value
    if ($LASTEXITCODE) { throw 'IDF environment failed' }
    foreach ($line in $vars) {
        if($line -match '^(\w+)=(.*)$'){[Environment]::SetEnvironmentVariable($Matches[1],[Environment]::ExpandEnvironmentVariables($Matches[2]),'Process')}
    }
    $env:PATH="$env:IDF_PYTHON_ENV_PATH\Scripts;$env:PATH"
    $board='esp32-s3-touch-amoled-2.16'
    $variant=if ($Original) {$board} else {"$board-s3voice"}
    if ($Tests) {
        $env:PATH="D:\Git\bin;$env:PATH"
        python "$PSScriptRoot\tests\xiaozhi_host.py"
    }
    else { python scripts/build.py "waveshare/$board" --name $variant --zip }
    if ($LASTEXITCODE) { throw "Build or tests failed ($LASTEXITCODE)" }
    if (!$Tests -and !$Original) {
        python "$PSScriptRoot\tools\export-xiaozhi.py" "D:\Arduino\Firmware\XiaoZhi-S3Voice"
        if ($LASTEXITCODE) { throw "Firmware verification failed" }
    }
} finally { Pop-Location }
