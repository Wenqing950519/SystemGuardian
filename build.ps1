# 建置 System Guardian，並把可直接執行的版本放到 dist 資料夾。
# 用法：.\build.ps1 [-Test]
param([switch]$Test)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# 中繼檔放在短路徑，避免專案位於深層資料夾時超過 Windows 260 字元限制。
$env:GUARDIAN_BUILD = Join-Path ([IO.Path]::GetTempPath()) 'SystemGuardian.build'
$env:MSBUILDDISABLENODEREUSE = '1'
$dist = Join-Path $PSScriptRoot 'dist'

$running = Get-Process SystemGuardian, SystemGuardian.Dashboard -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($dist, 'OrdinalIgnoreCase') }
if ($running) { throw '請先從右鍵選單結束 System Guardian，並關閉監控中心，再重新建置。' }

$projects = 'src\Guardian.Agent', 'src\Guardian.Dashboard'
if ($Test) { $projects += 'tests\Guardian.Tests' }
foreach ($project in $projects) {
    dotnet build $project -c Release -m:1 -v q --nologo
    if ($LASTEXITCODE) { throw "建置失敗：$project" }
}
if ($Test) {
    & "$env:GUARDIAN_BUILD\bin\Guardian.Tests\release\Guardian.Tests.exe"
    if ($LASTEXITCODE) { throw '測試沒有全部通過，dist 維持原狀。' }
}

New-Item -ItemType Directory -Force $dist | Out-Null
foreach ($name in 'Guardian.Agent', 'Guardian.Dashboard') {
    Copy-Item "$env:GUARDIAN_BUILD\bin\$name\release\*" $dist -Exclude '*.pdb' -Force
}
Write-Host "完成：$dist\SystemGuardian.exe"
