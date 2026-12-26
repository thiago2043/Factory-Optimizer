param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$IncludeT3,
    [switch]$SkipGodot,
    [switch]$NoClipboard,
    [switch]$VerboseGit,
    [string]$Filter = '',
    [string[]]$ExtraTestArgs = @()
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$root = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
$coreProj  = Join-Path $root 'src\FactoryOptimizer.Core\FactoryOptimizer.Core.csproj'
$testsProj = Join-Path $root 'tests\FactoryOptimizer.Core.Tests\FactoryOptimizer.Core.Tests.csproj'
$godotProj = Join-Path $root 'src\FactoryOptimizer.Godot\FactoryOptimizer.Godot.csproj'

$logLines = [System.Collections.Generic.List[string]]::new()
$failedSteps = [System.Collections.Generic.List[string]]::new()

function Write-Log {
    param(
        [string]$Text = '',
        [ConsoleColor]$Color = [ConsoleColor]::Gray
    )
    $logLines.Add($Text)
    if ($Text.Length -eq 0) {
        Write-Host ''
    } else {
        Write-Host $Text -ForegroundColor $Color
    }
}

function Invoke-Step {
    param(
        [Parameter(Mandatory)][string]$Title,
        [Parameter(Mandatory)][scriptblock]$Action,
        [switch]$CompactBuild,
        [switch]$CompactTest
    )
    $stepSw = [System.Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $captured = [System.Collections.Generic.List[string]]::new()
    try {
        & $Action 2>&1 | ForEach-Object {
            $line = if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
            $captured.Add($line)
            Write-Host $line
        }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
    $stepSw.Stop()
    $elapsed = "{0:0.0}s" -f $stepSw.Elapsed.TotalSeconds

    if ($code -ne 0) {
        $failedSteps.Add($Title)
        Write-Log "FAIL $Title ($elapsed, exit=$code)" Red
        foreach ($l in $captured) {
            if ([string]::IsNullOrWhiteSpace($l)) { continue }
            if ($CompactBuild -and $l -match '^\s*(Restauração|Restore|Determinando|Determining|Build started|Tempo Decorrido|Time Elapsed)') { continue }
            $logLines.Add("  $($l.TrimEnd())")
        }
        return $false
    }

    if ($CompactBuild) {
        $warns = @($captured | Where-Object { $_ -match ':\s*warning\s+[A-Z]+\d+:' })
        $warnNote = if ($warns.Count -gt 0) { ", $($warns.Count) aviso(s)" } else { '' }
        Write-Log "OK   $Title ($elapsed$warnNote)" Green
        foreach ($w in $warns) { $logLines.Add("  $($w.TrimEnd())") }
    } elseif ($CompactTest) {
        $summary = @($captured | Where-Object { $_ -match '(Resumo|Total|Passed|Failed|Bem-sucedido|Falha|Aprovado|Skipped|Ignorado)' } | Select-Object -Last 3)
        Write-Log "OK   $Title ($elapsed)" Green
        foreach ($s in $summary) {
            if (-not [string]::IsNullOrWhiteSpace($s)) { $logLines.Add("  $($s.Trim())") }
        }
    } else {
        Write-Log "OK   $Title ($elapsed)" Green
    }
    return $true
}

$totalSw = [System.Diagnostics.Stopwatch]::StartNew()

try {
    $coreOk = Invoke-Step "Build Core ($Configuration)" -CompactBuild {
        & dotnet build $coreProj -c $Configuration --nologo -v:minimal '-clp:ErrorsOnly;WarningsOnly;NoSummary'
    }

    $testsBuildOk = $false
    if ($coreOk) {
        $testsBuildOk = Invoke-Step "Build Core.Tests ($Configuration)" -CompactBuild {
            & dotnet build $testsProj -c $Configuration --nologo -v:minimal '-clp:ErrorsOnly;WarningsOnly;NoSummary'
        }
    } else {
        Write-Log 'SKIP Build Core.Tests (Core falhou)' Yellow
    }

    if (-not $SkipGodot) {
        if ($coreOk) {
            [void](Invoke-Step "Build Godot ($Configuration)" -CompactBuild {
                & dotnet build $godotProj -c $Configuration --nologo -v:minimal '-clp:ErrorsOnly;WarningsOnly;NoSummary'
            })
        } else {
            Write-Log 'SKIP Build Godot (Core falhou)' Yellow
        }
    }

    if ($testsBuildOk) {
        $testsCsprojXml = Get-Content -LiteralPath $testsProj -Raw
        $isConsoleRunner = $testsCsprojXml -match '<OutputType>\s*Exe\s*</OutputType>'

        $testArgs = @()
        if (-not $IncludeT3) { $testArgs += '--skip-t3' }
        if ($ExtraTestArgs.Count -gt 0) { $testArgs += $ExtraTestArgs }

        if ($isConsoleRunner) {
            $label = if ($testArgs.Count -gt 0) { "Testes ($($testArgs -join ' '))" } else { 'Testes (completo + T3)' }
            [void](Invoke-Step $label -CompactTest {
                if ($testArgs.Count -gt 0) {
                    & dotnet run --project $testsProj -c $Configuration --no-build -- @testArgs
                } else {
                    & dotnet run --project $testsProj -c $Configuration --no-build
                }
            })
        } else {
            $dotnetTestArgs = @('test', $testsProj, '-c', $Configuration, '--no-build', '--nologo', '-v:minimal')
            if (-not [string]::IsNullOrWhiteSpace($Filter)) {
                $dotnetTestArgs += @('--filter', $Filter)
            }
            $label = if ([string]::IsNullOrWhiteSpace($Filter)) { 'Testes Core.Tests' } else { "Testes ($Filter)" }
            [void](Invoke-Step $label -CompactTest {
                & dotnet @dotnetTestArgs
            })
        }
    } else {
        Write-Log 'SKIP Testes Core.Tests (build falhou)' Yellow
    }

    $totalSw.Stop()
    if ($failedSteps.Count -eq 0) {
        Write-Log ("TOTAL: SUCESSO em {0:0.0}s" -f $totalSw.Elapsed.TotalSeconds) Green
    } else {
        Write-Log ("TOTAL: $($failedSteps.Count) falha(s) [{0}] em {1:0.0}s" -f ($failedSteps -join ', '), $totalSw.Elapsed.TotalSeconds) Red
    }

    if (Get-Command git -ErrorAction SilentlyContinue) {
        $gitLines = @(& git -C $root status --short)
        $modCount = @($gitLines | Where-Object { $_ -match '^\s*M|^M' }).Count
        $newCount = @($gitLines | Where-Object { $_ -match '^\?\?' }).Count
        $otherCount = $gitLines.Count - $modCount - $newCount
        Write-Log "Git: $modCount mod, $newCount novos$(if ($otherCount -gt 0) { ", $otherCount outros" })" Yellow
        if ($VerboseGit) {
            foreach ($gl in $gitLines) { $logLines.Add("  $gl") }
        }
    }
} catch {
    $failedSteps.Add('Script')
    Write-Log "ERRO: $($_.Exception.Message)" Red
} finally {
    if (-not $NoClipboard -and $logLines.Count -gt 0) {
        try {
            $clipText = ($logLines -join [Environment]::NewLine).TrimEnd()
            Set-Clipboard -Value $clipText
            Write-Host 'Saída compacta copiada para a área de transferência (Ctrl+V).' -ForegroundColor DarkCyan
        } catch {
            Write-Host "Aviso: não foi possível copiar para a área de transferência: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

if ($failedSteps.Count -gt 0) {
    exit 1
}
