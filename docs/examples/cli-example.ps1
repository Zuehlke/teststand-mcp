# Builds a small sequence file with the command line of TestStandMCP.exe, runs it, exports it and
# rebuilds it from the model. No MCP client involved. Guide: docs/cli-mode.md
#
#   powershell -ExecutionPolicy Bypass -File docs\examples\cli-example.ps1 -Exe <TestStandMCP.exe> -OutDir <folder>
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# One process per use: runs the given tools in order. $Calls is a list of @(tool, arguments).
function Invoke-Tool([object[]]$Calls) {
    $line = @()
    foreach ($call in $Calls) {
        $file = Join-Path $OutDir ("args-{0}.json" -f ($line.Count / 4))
        $call[1] | ConvertTo-Json -Depth 5 | Set-Content -Path $file -Encoding UTF8
        $line += '--call', $call[0], '--args', $file
    }
    $answer = & $Exe @line
    if ($LASTEXITCODE -ne 0) { throw "Exit code ${LASTEXITCODE}: $answer" }
    $answer
}

$seq   = Join-Path $OutDir 'DemoTestsequenz.seq'
$copy  = Join-Path $OutDir 'Rebuilt.seq'
$model = Join-Path $OutDir 'DemoTestsequenz.json'
$state = Join-Path $OutDir 'state.json'
$main  = @{ file_path = $seq; sequence_name = 'MainSequence' }

Write-Host "== 1. Engine"
(Invoke-Tool @(, @('get_engine_paths', @{})) | ConvertFrom-Json).versionString

Write-Host "`n== 2. Build the sequence (five tools, one process)"
Invoke-Tool @(
    @('create_sequence_file', @{ file_path = $seq; overwrite = $true; file_format = 'xml' }),
    @('insert_variables_bulk', ($main + @{ scope = 'Locals'; variables = @(@{ name = 'Voltage'; data_type = 'number' }) })),
    @('insert_steps_bulk', @{ sequence_file_path = $seq; sequence_name = 'MainSequence'; step_group = 'Main'; steps = @(
        @{ step_name = 'Measure'; step_type = 'Statement'; expression = 'Locals.Voltage = 5.02' },
        @{ step_name = 'If_Plausible'; step_type = 'NI_Flow_If'; expression = 'Locals.Voltage > 0' },
        @{ step_name = 'Check_Voltage'; step_type = 'NumericLimitTest'; expression = 'Step.Result.Numeric = Locals.Voltage'; expression_type = 'Pre' },
        @{ step_name = 'End_If'; step_type = 'NI_Flow_End' }) }),
    @('set_numeric_limits', ($main + @{ step_group = 'Main'; step_name = 'Check_Voltage'; low_limit = 4.75; high_limit = 5.25; units = 'V' })),
    @('audit_sequence_references', $main)
)

Write-Host "`n== 3. Run it with Single Pass"
# The results are only in memory, so they are read in the same process as the run.
$answers = Invoke-Tool @(
    @('run_sequence', @{ sequence_file_path = $seq; sequence_name = 'Single Pass'; timeout_seconds = 60 }),
    @('get_execution_results', @{ execution_id = '1' }))
$run = $answers[0] | ConvertFrom-Json
"Result: $($run.result)"
($answers[1] | ConvertFrom-Json).step_results.sub_results | Format-Table step_name, step_type, status, numeric_value | Out-String

Write-Host "`n== 4. Export, twice: the second run finds nothing to do"
foreach ($pass in 1, 2) {
    & $Exe export $seq --out $model --state $state
    if ($LASTEXITCODE -ne 0) { throw "Export ended with exit code $LASTEXITCODE" }
}

Write-Host "`n== 5. Rebuild from the model and compare"
$answers = Invoke-Tool @(
    @('create_sequence_file', @{ file_path = $copy; overwrite = $true }),
    @('import_sequence_file', @{ model_path = $model; dest_file_path = $copy }),
    @('diff_sequence_files', @{ file_path_1 = $seq; file_path_2 = $copy }))
$diff = $answers[-1] | ConvertFrom-Json
"Differences: $($diff.totalDifferences), identical: $($diff.identical)"
if ($run.result -ne 'Passed' -or -not $diff.identical) { throw 'The example did not end as expected.' }

Remove-Item (Join-Path $OutDir 'args-*.json')
Write-Host "`nOK. Files are in $OutDir"
