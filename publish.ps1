# Izdaja AI Config: testi -> en samostojen .exe (win-x64, vgrajen .NET) -> zip.
# Uporaba:  powershell -ExecutionPolicy Bypass -File publish.ps1 [-SkipTests]
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$app = Join-Path $root 'src\AiConfig.App\AiConfig.App.csproj'
$out = Join-Path $root 'publish'

[xml]$proj = Get-Content $app
$version = ($proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

if (-not $SkipTests) {
    Write-Host "== Testi"
    dotnet test (Join-Path $root 'tests\AiConfig.Tests') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Testi niso uspeli - izdaja prekinjena." }
}

Write-Host "== Publish $version"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish $app -c Release -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish ni uspel." }

$exe = Join-Path $out 'AiConfig.exe'
if (-not (Test-Path $exe)) { throw "Ni $exe" }
Copy-Item (Join-Path $root 'README.md') $out

$zip = Join-Path $out "AiConfig-$version-win-x64.zip"
Compress-Archive -Path $exe, (Join-Path $out 'README.md') -DestinationPath $zip -Force

$hash = (Get-FileHash $exe -Algorithm SHA256).Hash
"$hash  AiConfig.exe" | Set-Content -Encoding ascii (Join-Path $out 'SHA256SUMS.txt')

$sizeMb = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "== Narejeno"
Write-Host "   $exe ($sizeMb MB)"
Write-Host "   $zip"
Write-Host "   SHA256 $hash"
