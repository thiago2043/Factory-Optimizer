param([switch]$Editor)
$ErrorActionPreference = "Stop"
$godotDir = Join-Path $PSScriptRoot "src\FactoryOptimizer.Godot"

function Test-GodotDotNet([string]$exePath) {
    # A API do Godot precisa acompanhar o executavel original, inclusive quando o PATH aponta para um atalho.
    $apiDll = Join-Path (Split-Path -Parent $exePath) 'GodotSharp\Api\Debug\GodotSharp.dll'
    Test-Path -LiteralPath $apiDll -PathType Leaf
}

$godotExe = Get-Command godot_mono, godot4, godot, 'Godot*mono*.exe' -CommandType Application -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notmatch 'console' -and (Test-GodotDotNet $_.Source) } |
    Select-Object -First 1 -ExpandProperty Source

if (-not $godotExe) {
    $wingetPkgDir = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path -LiteralPath $wingetPkgDir) {
        $godotExe = Get-ChildItem -LiteralPath $wingetPkgDir -Directory -Filter 'GodotEngine.GodotEngine.Mono_*' |
            Get-ChildItem -Recurse -File -Filter 'Godot*mono*.exe' |
            Where-Object { $_.Name -notmatch 'console' -and (Test-GodotDotNet $_.FullName) } |
            Select-Object -First 1 -ExpandProperty FullName
    }
}
if (-not $godotExe) {
    throw 'Godot 4 .NET nao encontrado. Verifique se GodotSharp\Api\Debug esta junto do executavel.'
}

if (-not $Editor) {
    & dotnet build (Join-Path $godotDir 'FactoryOptimizer.Godot.csproj') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao compilar o Factory Optimizer.' }
}
$godotArgs = @('--path', ('"' + $godotDir + '"'))
if ($Editor) { $godotArgs += '--editor' }
Start-Process -FilePath $godotExe -WorkingDirectory (Split-Path -Parent $godotExe) -ArgumentList $godotArgs
