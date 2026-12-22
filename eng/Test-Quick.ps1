#Requires -Version 7.0
<#
.SYNOPSIS
Runs a few Unit, Component or Integration tests in seconds while you work (Windows).

.DESCRIPTION
Builds with the .NET SDK of this computer into artifacts/quick and runs the test program directly. Unit and Integration
tests get a throwaway PostgreSQL container (the image pinned in compose.yaml, data in memory) in the already running WSL
distribution. It is removed afterwards, and it stops by itself after 15 minutes (or 2 minutes after a longer -TimeoutSeconds) when this script was killed.

Feedback only: it never replaces eng/Test-WithPostgres.ps1 before a release. It needs -Class or -Method and fails when
no test matches, so a typing mistake never looks like a pass.

.EXAMPLE
pwsh -NoProfile -File D:\Projects\PremiereCalendar\eng\Test-Quick.ps1 -Project Unit -Class ViewSyncServiceTests
.EXAMPLE
pwsh -NoProfile -File D:\Projects\PremiereCalendar\eng\Test-Quick.ps1 -Project Integration -Method PostgreSQL_ -BuildOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Unit', 'Component', 'Integration')][string] $Project,
    # Class names without the namespace, separated by commas.
    [ValidatePattern('^[A-Za-z0-9_]+(,[A-Za-z0-9_]+)*$')][string[]] $Class = @(),
    # Parts of test names, separated by commas.
    [ValidatePattern('^[A-Za-z0-9_]+(,[A-Za-z0-9_]+)*$')][string[]] $Method = @(),
    # Compile first, outside a queue, and run later with -NoBuild.
    [switch] $BuildOnly,
    [switch] $NoBuild,
    [ValidateRange(1, 16)][int] $MaxThreads = 4,
    [ValidateRange(30, 1800)][int] $TimeoutSeconds = 300,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]*$')]
    [string] $WslDistribution = $(if ($env:COMPUTERNAME -eq 'PC-MARC') { 'PC-MARC-Dev' } else { 'Ubuntu-24.04' })
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Wsl.Transport.ps1')
# "pwsh -File" passes a,b as one text.
$Class = @($Class | ForEach-Object { $_ -split ',' })
$Method = @($Method | ForEach-Object { $_ -split ',' })
if (-not $Class -and -not $Method) { throw 'Name the tests with -Class or -Method. Use eng/Test-WithPostgres.ps1 for a complete suite.' }
$root = Split-Path -Parent $PSScriptRoot
$name = "PremiereCalendar.${Project}Tests"
$artifacts = Join-Path $root 'artifacts/quick'
# One wrong name between good ones would be skipped without a word: a file can hold a part of another class.
$source = (Get-ChildItem -LiteralPath (Join-Path $root "tests/$name") -Filter *.cs -File | Get-Content -Raw) -join "`n"
foreach ($wanted in $Class) { if ($source -notmatch "\bclass $wanted\b") { throw "tests/$name has no class $wanted." } }
foreach ($wanted in $Method) { if ($source -notmatch "(?i)\b(void|Task)\s+\w*$wanted\w*\s*\(") { throw "tests/$name has no test with $wanted in its name." } }
$clock = [Diagnostics.Stopwatch]::StartNew()

function Invoke-QuickDocker([string] $Script, [int] $Seconds) {
    # The local engine only: an inherited Docker context must never lead to the NAS.
    $text = "unset DOCKER_CONTEXT; export DOCKER_HOST=unix:///var/run/docker.sock`n$Script`n" -replace "`r`n", "`n"
    $start = New-HarnessWslStartInfo @('-d', $WslDistribution, '--exec', 'timeout', "${Seconds}s", 'bash', '-s')
    $result = Invoke-HarnessWslClient $start -InputText $text -TimeoutSeconds ($Seconds + 15) -CaptureOutput
    Assert-WslTransportCompletion $result ($Seconds + 15)
    if ($result.ExitCode -ne 0) { throw "PostgreSQL container command failed (exit $($result.ExitCode)): $($result.Output)" }
    return $result.Output.Trim()
}

if (-not $NoBuild) {
    $build = & dotnet build (Join-Path $root "tests/$name/$name.csproj") -v q -nologo -maxcpucount:2 -nodeReuse:false -p:UseArtifactsOutput=true "-p:ArtifactsPath=$artifacts" 2>&1
    if ($LASTEXITCODE -ne 0) { $build | Select-String ' error ' | Select-Object -Unique | ForEach-Object { Write-Host $_.Line }; exit 1 }
    Write-Host ("Built in {0:N0} s." -f $clock.Elapsed.TotalSeconds)
}
if ($BuildOnly) { exit 0 }
$program = Join-Path $artifacts "bin/$name/debug/$name.exe"
if (-not (Test-Path -LiteralPath $program)) { throw "$program does not exist. Run without -NoBuild first." }

$container = $null
$server = $null
try {
    if ($Project -ne 'Component') {
        if ((Get-Content -LiteralPath (Join-Path $root 'compose.yaml') -Raw) -notmatch 'image:\s*(postgres:\S+@sha256:[0-9a-f]{64})') { throw 'compose.yaml names no pinned PostgreSQL image.' }
        $image = $Matches[1]
        Assert-HarnessWslRunning $WslDistribution
        $container = "pc-quick-$([Guid]::NewGuid().ToString('N').Substring(0, 12))"
        $password = [Guid]::NewGuid().ToString('N')
        # Ready means: the final server answers over TCP. The one that prepares the data listens on a socket only.
        $port = Invoke-QuickDocker @"
export POSTGRES_PASSWORD='$password'
docker run -d --rm --pull=never --name $container --label premierecalendar.quick=1 --cpus=2 --memory=1g --tmpfs /var/lib/postgresql \
  -e POSTGRES_PASSWORD -e POSTGRES_USER=premierecalendar -e POSTGRES_DB=postgres -p 127.0.0.1::5432 --entrypoint timeout '$image' \
  $([Math]::Max(900, $TimeoutSeconds + 120)) docker-entrypoint.sh postgres -c max_connections=300 -c fsync=off -c synchronous_commit=off -c full_page_writes=off >/dev/null || exit 1
for attempt in `$(seq 1 120); do
  if docker exec $container pg_isready -q -h 127.0.0.1 -U premierecalendar; then docker port $container 5432 | head -n 1 | sed 's/.*://'; exit 0; fi
  sleep 0.25
done
echo 'PostgreSQL was not ready within its limit.'; exit 1
"@ 60
        if ($port -notmatch '^\d+$') { throw "PostgreSQL gave no port: $port" }
        $server = "Host=127.0.0.1;Port=$port;Username=premierecalendar;Password=$password;Database=postgres"
    }

    $arguments = @($Class | ForEach-Object { '-class', "PremiereCalendar.${Project}Tests.$_" }) + @($Method | ForEach-Object { '-method', "*$_*" }) + @('-maxThreads', "$MaxThreads")
    $start = [Diagnostics.ProcessStartInfo]::new($program)
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    if ($server) { $start.Environment['PREMIERECALENDAR_TEST_POSTGRES'] = $server }
    $run = [Diagnostics.Process]::Start($start)
    $output = $run.StandardOutput.ReadToEndAsync(); $errors = $run.StandardError.ReadToEndAsync()
    if (-not $run.WaitForExit($TimeoutSeconds * 1000)) { $run.Kill($true); throw "The tests did not end within $TimeoutSeconds seconds." }
    $code = $run.ExitCode
    $log = Join-Path $artifacts "last-$($Project.ToLowerInvariant()).log"
    $text = ($output.GetAwaiter().GetResult() + $errors.GetAwaiter().GetResult()) -replace "`e\[[0-9;]*m", ''
    Set-Content -LiteralPath $log -Value $text
    $text -split '\r?\n' | Select-String '\[FAIL\]|Total: ' -Context 0, 5 | ForEach-Object {
        Write-Host $_.Line
        if ($_.Line -match '\[FAIL\]') { $_.Context.PostContext | ForEach-Object { Write-Host $_ } }
    }
    if ($text -notmatch 'Total: ([1-9]\d*)') { Write-Host "No test matches. Log: $log"; $code = 1 }
    Write-Host ("Quick {0} tests: exit {1}, {2:N0} s. Log: {3}" -f $Project, $code, $clock.Elapsed.TotalSeconds, $log)
}
finally {
    if ($container) {
        try { [void] (Invoke-QuickDocker "docker rm -f $container >/dev/null 2>&1 || true" 30) }
        catch { Write-Warning "$container could not be removed; it stops by itself. $($_.Exception.Message)" }
    }
}
exit $code
