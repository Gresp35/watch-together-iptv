# Watch Together — derleme + paketleme (Windows + macOS)
# Kullanım:  powershell -ExecutionPolicy Bypass -File build.ps1   [-SkipTests]
# Çıktı: dist\WatchTogether-v<sürüm>-Windows.zip, -Mac-AppleSilicon.zip, -Mac-Intel.zip
param([switch]$SkipTests, [string]$Version = "2.0.0")
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not $SkipTests) {
    dotnet test tests/SteamWatchTogether.Tests --filter "FullyQualifiedName!~AppE2E&FullyQualifiedName!~SteamTests"
    if ($LASTEXITCODE -ne 0) { throw "Testler başarısız" }
}

$dist = Join-Path $PSScriptRoot 'dist'
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory $dist | Out-Null

function Publish($rid, $out) {
    dotnet publish src/SteamWatchTogether -c Release -r $rid --self-contained true -p:DebugType=None -p:Version=$Version -o $out
    if ($LASTEXITCODE -ne 0) { throw "Publish başarısız: $rid" }
}

# ── Windows ──
$win = Join-Path $dist 'win\WatchTogether'
Publish 'win-x64' (Join-Path $win 'SteamWatchTogether')
foreach ($f in Get-ChildItem packaging\windows) {
    $content = [IO.File]::ReadAllText($f.FullName)
    if ($f.Extension -eq '.bat') { $content = $content -replace "`r?`n", "`r`n" }
    [IO.File]::WriteAllText((Join-Path $win $f.Name), $content, (New-Object Text.UTF8Encoding($f.Extension -eq '.txt')))
}
Compress-Archive -Path $win -DestinationPath (Join-Path $dist "WatchTogether-v$Version-Windows.zip") -CompressionLevel Optimal

# ── macOS (Apple Silicon + Intel) ──
foreach ($m in @(@{rid='osx-arm64'; name='Mac-AppleSilicon'}, @{rid='osx-x64'; name='Mac-Intel'})) {
    $pub = Join-Path $dist "mac\$($m.rid)"
    Publish $m.rid $pub
    python packaging\macos\make_app.py $pub (Join-Path $dist "WatchTogether-v$Version-$($m.name).zip") $Version packaging\macos\OKU_BENI_MAC.txt
    if ($LASTEXITCODE -ne 0) { throw "Mac paketi başarısız: $($m.rid)" }
}

Get-ChildItem $dist -Filter *.zip | ForEach-Object { "{0,-45} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB) }
