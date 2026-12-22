#Requires -Version 7.0
<#
.SYNOPSIS
Proves that new tests fail without the change they belong to (Windows).

.DESCRIPTION
Puts the current commit in the worktree .wt/proof, adds the test files that are not committed yet, takes the application
code (or only -OldPath) from -Base, and runs the tests there with eng/Test-Quick.ps1. Your own files are never changed.
Use -Base HEAD for a change that is not committed yet.

Exit 0: every test that ran failed, so each one notices the missing change. Exit 1: a test passed on the old code.
Exit 2: nothing was proved, for example because the tests do not compile with the old code. Then name only the changed
files in -OldPath.

.EXAMPLE
pwsh -NoProfile -File D:\Projects\PremiereCalendar\eng\Test-OnOldCode.ps1 -Base main -Project Component -Method Opening_ -OldPath PremiereCalendar/Components/Pages/Settings.razor.cs
#>
[CmdletBinding()]
param(
    # Commit or branch without the change.
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_./~^-]*$')][string] $Base,
    [Parameter(Mandatory)][ValidateSet('Unit', 'Component', 'Integration')][string] $Project,
    [string[]] $Class = @(),
    [string[]] $Method = @(),
    # Files or folders of the application that go back to -Base, separated by commas.
    [ValidatePattern('^PremiereCalendar(/[^,]+)?(,PremiereCalendar(/[^,]+)?)*$')][string[]] $OldPath = @('PremiereCalendar')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$OldPath = @($OldPath | ForEach-Object { $_ -split ',' })

function Invoke-Git([string] $Folder, [string[]] $Arguments) {
    $output = & git -C $Folder @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $output" }
    return @($output | Where-Object { $_ -is [string] -and $_ })
}

# A failure before the tests run must not look like "a test passed on the old code".
trap { Write-Host "Nothing proved: $_"; exit 2 }
$primary = Split-Path -Parent "$(Invoke-Git $root @('rev-parse', '--path-format=absolute', '--git-common-dir'))"
$proof = Join-Path $primary '.wt/proof'
$head = "$(Invoke-Git $root @('rev-parse', 'HEAD'))"
$old = "$(Invoke-Git $root @('rev-parse', '--verify', "$Base^{commit}"))"
# Compared with your files as they are now, so a change that is not committed yet counts too.
$changed = @(Invoke-Git $root (@('diff', '--name-only', $old, '--') + $OldPath)) + @(Invoke-Git $root (@('ls-files', '--others', '--exclude-standard', '--') + $OldPath))
if (-not $changed) { throw "The application code of $Base is the same as yours." }
$created = $false
if (Test-Path -LiteralPath $proof) { throw "$proof exists: another proof runs, or one was cut off. Look at it, then remove it with: git worktree remove --force `"$proof`"" }
$code = 2
try {
    [void] (Invoke-Git $primary @('worktree', 'add', '--detach', $proof, $head))
    $created = $true
    $tests = @(Invoke-Git $root @('diff', '--name-only', '--diff-filter=d', 'HEAD', '--', 'tests')) + @(Invoke-Git $root @('ls-files', '--others', '--exclude-standard', '--', 'tests'))
    foreach ($file in $tests) {
        [void] (New-Item -ItemType Directory -Force -Path (Split-Path -Parent (Join-Path $proof $file)))
        Copy-Item -LiteralPath (Join-Path $root $file) -Destination (Join-Path $proof $file) -Force
    }
    foreach ($path in $OldPath) {
        # Files that are new since the base go away; the others get their old content.
        Invoke-Git $root @('diff', '--name-only', '--diff-filter=A', $old, $head, '--', $path) | ForEach-Object { Remove-Item -LiteralPath (Join-Path $proof $_) }
        if (Invoke-Git $root @('ls-tree', '--name-only', $old, '--', $path)) { [void] (Invoke-Git $proof @('checkout', $old, '--', $path)) }
    }

    $arguments = @('-NoProfile', '-File', (Join-Path $proof 'eng/Test-Quick.ps1'), '-Project', $Project)
    if ($Class) { $arguments += '-Class', ($Class -join ',') }
    if ($Method) { $arguments += '-Method', ($Method -join ',') }
    $output = @(& pwsh @arguments 2>&1 | ForEach-Object { "$_" })
    $output | Where-Object { $_ -match '\[FAIL\]|Total: | error |No test matches' } | ForEach-Object { Write-Host $_.Trim() }
    if (($output -join "`n") -match 'Total: ([1-9]\d*), Errors: (\d+), Failed: (\d+), Skipped: (\d+)') {
        $total, $failed = [int] $Matches[1], ([int] $Matches[2] + [int] $Matches[3])
        $code = $failed -eq $total ? 0 : 1
        Write-Host ($code -eq 0 ? "Proved: all $total tests fail on the old code." : "NOT proved: $($total - $failed) of $total tests pass on the old code (or were skipped).")
    }
    else { Write-Host 'Nothing proved: the tests did not run. When they do not compile with the old code, name only the changed files in -OldPath.' }
}
finally {
    # Only the worktree that this run made; git does not delete ignored build output on every machine at once.
    if ($created) {
        & git -C $primary worktree remove --force $proof 2>&1 | Out-Null
        if (Test-Path -LiteralPath $proof) { Remove-Item -LiteralPath $proof -Recurse -Force -ErrorAction SilentlyContinue; & git -C $primary worktree prune }
        if (Test-Path -LiteralPath $proof) { Write-Warning "$proof could not be removed completely." }
    }
}
exit $code
