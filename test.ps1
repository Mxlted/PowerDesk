<#
.SYNOPSIS
    Run the PowerDesk suite in the background. Use -Wait to report failures to the caller.
.PARAMETER NoBuild
    Reuse the Release build that build.ps1 just created.
#>
[CmdletBinding()]
param(
    [switch]$Wait,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$results = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot 'TestResults')
$run = Join-Path $results.FullName "PowerDesk-$([guid]::NewGuid().ToString('N'))"
$arguments = 'test PowerDesk.slnx -c Release --nologo -v quiet -m:2'
if ($NoBuild) {
    $arguments += ' --no-build'
} else {
    $arguments += ' --artifacts-path artifacts\tests'
}

$start = @{
    FilePath               = 'dotnet'
    ArgumentList           = $arguments
    WorkingDirectory       = $PSScriptRoot
    WindowStyle            = 'Hidden'
    RedirectStandardOutput = "$run.log"
    RedirectStandardError  = "$run.err.log"
}
$test = Start-Process @start -PassThru

# Windows PowerShell needs an open process handle to read the exit code after the test run.
$null = $test.Handle
if (!$test.HasExited) { $test.PriorityClass = 'BelowNormal' }
if (!$Wait) {
    Write-Host "Running tests in the background. Output in $run.log and $run.err.log"
    return $test
}

try {
    $test.WaitForExit()
    Get-Content -LiteralPath "$run.log", "$run.err.log"
    if ($test.ExitCode -ne 0) { throw "Tests failed (exit $($test.ExitCode)). See $run.log and $run.err.log" }
} finally {
    $test.Dispose()
}
