#Requires -Version 7.0
# Docker-free checks for the release-step speed changes: shared cache volumes, the Trivy database age gate,
# concurrent Trivy/Syft failure propagation, the -WhatIf plans and the Dockerfile cache mounts.
[CmdletBinding()]
param([string] $PythonExecutable)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $root 'eng/release/ReleaseCommon.ps1')
$count = 0
function Assert-Speed([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "Release speed check failed: $Message" }
    $script:count++
}
if (-not $PythonExecutable) {
    $found = Get-Command python3, python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $found) { throw 'Python 3 is required.' }
    $PythonExecutable = $found.Source
}
$work = Join-Path $root "artifacts/release-speed-tests/$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$null = New-Item -ItemType Directory -Path $work -Force

# --- shared cache volumes: names, labels and the refuse-foreign-volume rule (stubbed Docker)
$trivy = Get-ReleaseCacheVolume 'trivy'; $nuget = Get-ReleaseCacheVolume 'nuget'
Assert-Speed ($trivy.Name -ceq 'premierecalendar-release-trivy-db' -and $trivy.Label -ceq 'premierecalendar.release-cache=trivy') 'Trivy cache volume name/label changed.'
Assert-Speed ($nuget.Name -ceq 'premierecalendar-release-nuget-packages' -and $nuget.Label -ceq 'premierecalendar.release-cache=nuget') 'NuGet cache volume name/label changed.'
$script:Calls = [Collections.Generic.List[string]]::new(); $script:Existing = @{}; $script:HideFromProbe = $false
function Invoke-ReleaseDockerClient {
    param([string[]] $DockerArguments, [double] $CallLimit = 0, [switch] $CaptureOutput, $StandardErrorWriter)
    $script:Calls.Add("client $($DockerArguments -join ' ')")
    $name = $DockerArguments[-1]
    if ($script:Existing.ContainsKey($name)) { [pscustomobject]@{ ExitCode = 0; Output = "$($script:Existing[$name])`n" } } else { [pscustomobject]@{ ExitCode = 1; Output = '' } }
}
function Invoke-LocalDocker {
    $script:Calls.Add("run $($args -join ' ')")
    # docker volume create returns an existing volume unchanged; a new one gets the requested label.
    if ($args[0] -eq 'volume' -and $args[1] -eq 'create' -and -not $script:Existing.ContainsKey($args[-1]) -and -not $script:HideFromProbe) { $script:Existing[$args[-1]] = ($args[3] -split '=', 2)[1] }
}
$null = Initialize-ReleaseCacheVolume 'trivy'
Assert-Speed (@($script:Calls | Where-Object { $_ -like 'run volume create --label premierecalendar.release-cache=trivy premierecalendar-release-trivy-db' }).Count -eq 1) 'A missing cache volume was not created with its label.'
Assert-Speed (@($script:Calls | Where-Object { $_ -like 'client volume inspect*' }).Count -eq 2) 'A created cache volume was not re-inspected for its label.'
$script:Calls.Clear(); $script:Existing['premierecalendar-release-trivy-db'] = 'trivy'
$null = Initialize-ReleaseCacheVolume 'trivy'
Assert-Speed ($script:Calls.Count -eq 1 -and $script:Calls[0] -like 'client volume inspect*') 'An existing labelled cache volume needed more than one Docker call or was recreated.'
$script:Existing['premierecalendar-release-nuget-packages'] = ''
$refused = $false
try { $null = Initialize-ReleaseCacheVolume 'nuget' } catch { $refused = $_.Exception.Message -like '*lacks the label*' }
Assert-Speed $refused 'A same-named volume without the release-cache label was accepted.'
# A probe that fails although an unlabelled volume exists (for example a timed-out client) must not adopt it.
$script:Existing.Remove('premierecalendar-release-nuget-packages')
$script:HideFromProbe = $true
$refusedAfterCreate = $false
try { $null = Initialize-ReleaseCacheVolume 'nuget' } catch { $refusedAfterCreate = $_.Exception.Message -like '*after create*' }
$script:HideFromProbe = $false
Assert-Speed $refusedAfterCreate 'A volume that still lacks the label after create was adopted.'
Remove-Item Function:\Invoke-ReleaseDockerClient, Function:\Invoke-LocalDocker
. (Join-Path $root 'eng/release/ReleaseCommon.ps1')

# --- Trivy database age gate (summarize_scan.py), including that the other checks still decide the exit code
$bundle = Join-Path $work 'bundle'; $null = New-Item -ItemType Directory -Path $bundle
function New-ScanFixture([string] $Name, $ScannersJson, [switch] $Vulnerable) {
    $dir = Join-Path $work $Name; $null = New-Item -ItemType Directory -Path $dir
    $results = if ($Vulnerable) { '[{"Vulnerabilities":[{"Severity":"HIGH","FixedVersion":"1.2"}]}]' } else { '[{"Vulnerabilities":null}]' }
    Set-Content -LiteralPath (Join-Path $dir 'release-9.9.9-trivy.json') -Value "{`"Results`":$results}"
    Set-Content -LiteralPath (Join-Path $dir 'release-9.9.9-sbom.cdx.json') -Value '{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"name":"x"}]}'
    Set-Content -LiteralPath (Join-Path $dir 'release-9.9.9-audit.json') -Value '{"sourceRevision":"r","archiveSha256":"a","checks":{"ok":true}}'
    Set-Content -LiteralPath (Join-Path $dir 'release-nuget-audit.log') -Value 'Project has no vulnerable packages'
    if ($null -ne $ScannersJson) { Set-Content -LiteralPath (Join-Path $dir 'release-9.9.9-scanners.json') -Value $ScannersJson }
    $dir
}
function New-ScannersJson([string] $UpdatedAt, [string] $CheckedAt = '2026-11-22T12:00:00Z', [string] $DownloadedAt = '2026-11-22T09:00:00Z') {
    $raw = (@{ Version = 2; UpdatedAt = $UpdatedAt; NextUpdate = '2026-11-23T00:00:00Z'; DownloadedAt = $DownloadedAt } | ConvertTo-Json -Compress)
    @{ trivyDbMetadataRaw = $raw; trivyDbCheckedAtUtc = $CheckedAt } | ConvertTo-Json
}
function Invoke-Summary([string] $Dir) {
    $output = & $PythonExecutable -I (Join-Path $root 'eng/release/summarize_scan.py') --bundle $Dir --version 9.9.9 2>&1
    [pscustomobject]@{ Exit = $LASTEXITCODE; Report = (Get-Content -LiteralPath (Join-Path $Dir 'release-9.9.9-scan-summary.json') -Raw -ErrorAction SilentlyContinue); Output = "$output" }
}
$fresh = Invoke-Summary (New-ScanFixture 'fresh' (New-ScannersJson '2026-11-21T20:00:00.123456789Z'))
Assert-Speed ($fresh.Exit -eq 0 -and $fresh.Report -match '"trivyDbFresh": true' -and $fresh.Report -match '"ageHours": 16.0') 'A 16 hour old Trivy DB did not pass with its age recorded.'
$oldDownload = Invoke-Summary (New-ScanFixture 'old-download' (New-ScannersJson '2026-11-21T20:00:00Z' -DownloadedAt '2026-11-22T05:30:00Z'))
Assert-Speed ($oldDownload.Exit -eq 1 -and $oldDownload.Report -match '"trivyDbFresh": false' -and $oldDownload.Report -match '"downloadAgeHours": 6.5') 'A cached DB downloaded more than 6 hours before the scan was accepted.'
$stale = Invoke-Summary (New-ScanFixture 'stale' (New-ScannersJson '2026-11-19T11:59:00Z'))
Assert-Speed ($stale.Exit -eq 1 -and $stale.Report -match '"trivyDbFresh": false') 'A Trivy DB older than 48 hours did not fail the scan summary.'
$unreadable = Invoke-Summary (New-ScanFixture 'unreadable' (@{ trivyDbMetadataRaw = 'not json'; trivyDbCheckedAtUtc = '2026-11-22T12:00:00Z' } | ConvertTo-Json))
Assert-Speed ($unreadable.Exit -eq 1 -and $unreadable.Report -match '"trivyDbFresh": false') 'Unreadable Trivy DB metadata did not fail.'
$future = Invoke-Summary (New-ScanFixture 'future' (New-ScannersJson '2026-11-23T12:00:00Z'))
Assert-Speed ($future.Exit -eq 1) 'A DB timestamp in the future (clock or metadata fault) was accepted.'
$missing = New-ScanFixture 'missing' $null
$missingFailed = $false
& $PythonExecutable -I (Join-Path $root 'eng/release/summarize_scan.py') --bundle $missing --version 9.9.9 2>&1 | Out-Null
Assert-Speed ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $missing 'release-9.9.9-scan-summary.json'))) 'A missing scanners evidence file did not stop the summary.'
$vulnerable = Invoke-Summary (New-ScanFixture 'vulnerable' (New-ScannersJson '2026-11-21T20:00:00Z') -Vulnerable)
Assert-Speed ($vulnerable.Exit -eq 1 -and $vulnerable.Report -match '"trivyZeroVulnerabilities": false' -and $vulnerable.Report -match '"trivyDbFresh": true') 'A vulnerability no longer fails when the DB is fresh.'

# --- deploy guard: settings that stop 1.2.20+ at startup
Assert-Speed (@(Get-AppDatabaseStartupBlockers @('      AppDatabase__Provider: PostgreSql', 'AppDatabase__Provider=PostgreSql', 'AppDatabase__PasswordFile=/run/secrets/x', 'AppDatabase__Path=')).Count -eq 0) 'A valid PostgreSQL configuration was reported as a startup blocker.'
Assert-Speed (@(Get-AppDatabaseStartupBlockers @('      AppDatabase__Path: /app/App_Data/premierecalendar.db')).Count -eq 1) 'A Compose AppDatabase__Path was not reported.'
Assert-Speed (@(Get-AppDatabaseStartupBlockers @('AppDatabase__Provider=Sqlite', '- "AppDatabase:Provider=Sqlite"')).Count -eq 2) 'A non-PostgreSql provider was not reported.'
Assert-Speed (@(Get-AppDatabaseStartupBlockers @('      AppDatabase__Provider: PostgreSql  # required')).Count -eq 0) 'A trailing Compose comment was read as part of the provider.'
$nu1900 = New-ScanFixture 'nu1900' (New-ScannersJson '2026-11-21T20:00:00Z')
Set-Content -LiteralPath (Join-Path $nu1900 'release-nuget-audit.log') -Value "warning NU1900: Error occurred while getting package vulnerability data`nProject has no vulnerable packages"
$nuSummary = Invoke-Summary $nu1900
Assert-Speed ($nuSummary.Exit -eq 1 -and $nuSummary.Report -match '"nugetAuditDataComplete": false') 'A NuGet audit log with NU1900 passed the scan summary.'

# --- concurrent Trivy/Syft script: failure propagation, separate logs, true overlap (bash with a stub docker)
$bash = $null
if ($IsWindows) {
    # Git for Windows' bash; the System32/WindowsApps bash.exe would start WSL instead.
    $bash = Get-Command bash -All -CommandType Application -ErrorAction SilentlyContinue | Where-Object { $_.Source -like '*\Git\*' } | ForEach-Object Source | Select-Object -First 1
}
else { $bash = (Get-Command bash -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)?.Source }
# Each scanner double announces its start and waits (up to 30 s) for the other one to start: a sequential script can
# never satisfy that rendezvous and fails with 70, so success proves overlap independently of host load.
$stub = 'pc_meet() { : > "$PC_SYNC/$1"; i=0; while [ ! -e "$PC_SYNC/$2" ]; do i=$((i+1)); [ $i -le 300 ] || return 70; sleep 0.1; done; }
docker() { case "$*" in *trivy-fixture*) pc_meet trivy syft || return 70; echo trivy-out; return ${TRIVY_EXIT:-0};; *syft-fixture*) pc_meet syft trivy || return 70; echo syft-out; return ${SYFT_EXIT:-0};; *meta-fixture*) echo meta-out; return ${META_EXIT:-0};; esac; return 99; }'
function Invoke-ScanScript([int] $TrivyExit, [int] $SyftExit, [string] $Name, [int] $MetaExit = 0) {
    $dir = Join-Path $work $Name; $null = New-Item -ItemType Directory -Path $dir
    $staged = Join-Path $dir 'staged'; $null = New-Item -ItemType Directory -Path $staged
    $posix = $dir -replace '\\', '/'
    $text = Get-ConcurrentScanScript -TrivyArguments @('run', 'trivy-fixture', "it's") -SyftArguments @('run', 'syft-fixture') `
        -TrivyLog "$posix/t.log" -SyftLog "$posix/s.log" -MetadataArguments @('run', 'meta-fixture') -MetadataFile "$posix/meta.json" -CleanupPath "$posix/staged" -DockerDefinition $stub
    $scriptPath = Join-Path $dir 'scan.sh'
    [IO.File]::WriteAllText($scriptPath, $text.Replace("`r`n", "`n"))
    $sync = Join-Path $dir 'sync'; $null = New-Item -ItemType Directory -Path $sync
    $env:PC_SYNC = $sync -replace '\\', '/'
    $env:TRIVY_EXIT = $TrivyExit; $env:SYFT_EXIT = $SyftExit; $env:META_EXIT = $MetaExit
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $null = & $bash ($scriptPath -replace '\\', '/') 2>&1
    $exit = $LASTEXITCODE; $elapsed = $clock.Elapsed.TotalSeconds
    Remove-Item Env:TRIVY_EXIT, Env:SYFT_EXIT, Env:META_EXIT, Env:PC_SYNC
    [pscustomobject]@{ Exit = $exit; Elapsed = $elapsed; Dir = $dir; Script = $scriptPath; Staged = $staged }
}
if ($bash) {
    $both = Invoke-ScanScript 0 0 'scan-ok'
    Assert-Speed ($both.Exit -eq 0) "Trivy and Syft did not overlap or failed (exit $($both.Exit), $([math]::Round($both.Elapsed, 2)) s)."
    Assert-Speed ((Get-Content -LiteralPath (Join-Path $both.Dir 't.log') -Raw).Trim() -ceq 'trivy-out' -and (Get-Content -LiteralPath (Join-Path $both.Dir 's.log') -Raw).Trim() -ceq 'syft-out') 'Per-tool logs are mixed up.'
    Assert-Speed (-not (Test-Path -LiteralPath $both.Staged)) 'The staged copy was not removed when the scan script ended.'
    Assert-Speed ((Get-Content -LiteralPath (Join-Path $both.Dir 'meta.json') -Raw).Trim() -ceq 'meta-out') 'The Trivy DB metadata was not captured after a successful scan.'
    $trivyFailed = Invoke-ScanScript 3 0 'scan-trivy'
    Assert-Speed ($trivyFailed.Exit -eq 11 -and -not (Test-Path -LiteralPath (Join-Path $trivyFailed.Dir 'meta.json')) -and -not (Test-Path -LiteralPath $trivyFailed.Staged)) 'A Trivy failure was not reported as exit 11 with cleanup and no metadata read.'
    Assert-Speed ((Invoke-ScanScript 0 0 'scan-meta' 5).Exit -eq 14) 'A failed DB metadata read did not fail the step (exit 14).'
    Assert-Speed ((Invoke-ScanScript 0 4 'scan-syft').Exit -eq 12) 'A Syft failure was not reported as exit 12.'
    Assert-Speed ((Invoke-ScanScript 3 4 'scan-both').Exit -eq 13) 'A double failure was not reported as exit 13.'
    $rerunSync = Join-Path $both.Dir 'sync-rerun'; $null = New-Item -ItemType Directory -Path $rerunSync
    $env:PC_SYNC = $rerunSync -replace '\\', '/'
    $env:TRIVY_EXIT = 0; $env:SYFT_EXIT = 0; $env:META_EXIT = 0
    $null = & $bash ($both.Script -replace '\\', '/') 2>&1
    $rerun = $LASTEXITCODE; Remove-Item Env:TRIVY_EXIT, Env:SYFT_EXIT, Env:META_EXIT, Env:PC_SYNC
    Assert-Speed ($rerun -eq 13) 'Existing scan logs were overwritten instead of refused.'
}
else { Write-Host 'SKIPPED: no bash found for the concurrent scan script checks.' }

# --- -WhatIf plans (no Docker) for the changed steps
$plansBundle = Join-Path $work 'plan-bundle'; $null = New-Item -ItemType Directory -Path $plansBundle
$config = [ordered]@{
    schema = 1; version = '9.9.9'; bundleName = 'plan-bundle'; imageTag = 'premierecalendar:plan'; resourcePrefix = 'planprefix'
    sdkImage = 'sdk-fixture'; runtimeImage = 'rt-fixture'; trivyImage = 'trivy-fixture'; syftImage = 'syft-fixture' }
Set-Content -LiteralPath (Join-Path $plansBundle 'release-config.json') -Value ($config | ConvertTo-Json)
$pwshExe = (Get-Process -Id $PID).Path
$scans = (& $pwshExe -NoProfile -File (Join-Path $root 'eng/release/Invoke-Scans.ps1') -Bundle $plansBundle -WhatIf 2>&1) -join "`n"
Assert-Speed ($scans -like '*premierecalendar-release-trivy-db*DB directory only*never deleted*' -and $scans -like '*side by side*' -and $scans -like '*older than 48 h*') 'Invoke-Scans -WhatIf lost the shared cache, concurrency or DB age lines.'
Assert-Speed ($scans -notlike '*scan cache volume*') 'Invoke-Scans still plans to delete a cache volume.'
$audit = (& $pwshExe -NoProfile -File (Join-Path $root 'eng/release/Invoke-NuGetAudit.ps1') -Bundle $plansBundle -WhatIf 2>&1) -join "`n"
Assert-Speed ($audit -like '*premierecalendar-release-nuget-packages*never deleted*' -and $audit -like '*HTTP cache on tmpfs*') 'Invoke-NuGetAudit -WhatIf lost the shared package volume or the fresh vulnerability metadata line.'
Assert-Speed (-not (Test-Path -LiteralPath (Join-Path $plansBundle 'release-nuget-audit.log'))) '-WhatIf wrote evidence.'

# --- NuGet audit container: read-only, tmpfs HTTP cache, packages on the labelled volume
$auditScript = Get-Content -LiteralPath (Join-Path $root 'eng/release/Invoke-NuGetAudit.ps1') -Raw
Assert-Speed ($auditScript -match '--read-only' -and $auditScript -match 'NUGET_HTTP_CACHE_PATH=/tmp/' -and $auditScript -match 'NUGET_PACKAGES=/nuget-packages' -and $auditScript -notmatch 'NUGET_PACKAGES=/tmp') 'The NuGet audit container lost read-only, the tmpfs HTTP cache or the package volume.'

# --- Dockerfile: restore and publish must mount the same package cache, and nothing else may reference it
$dockerfile = Get-Content -LiteralPath (Join-Path $root 'Dockerfile') -Raw
$mounts = [regex]::Matches($dockerfile, '(?m)^RUN --mount=type=cache,id=premierecalendar-nuget,target=/nuget-packages,sharing=locked \\\r?\n\s+dotnet (restore|publish)')
Assert-Speed ((@($mounts | ForEach-Object { $_.Groups[1].Value } | Sort-Object) -join ',') -ceq 'publish,restore') 'Restore and publish must both mount the NuGet cache (publish uses --no-restore).'
Assert-Speed ($dockerfile -match '(?m)^ENV NUGET_PACKAGES=/nuget-packages\s*$') 'The build stage must point NuGet at the cache mount.'
Assert-Speed (($dockerfile -split '(?m)^FROM ')[2] -notmatch 'nuget-packages') 'The development target must not depend on the cache mount.'
$runtimeStage = ($dockerfile -split '(?m)^FROM ')[3]
Assert-Speed ($runtimeStage -match '(?m)^\s+''icu-libs''' -and $runtimeStage -match 'DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false') 'The runtime image must carry ICU: without it accented titles never match unaccented ones.'

# Names of failed tests for a remote build: only failures, without arguments, each once; a broken report hides no other.
$failedRun = Join-Path $work 'failed-names'; [void] (New-Item -ItemType Directory -Path $failedRun)
$failedNames = Join-Path $failedRun 'failed-tests.txt'
[IO.File]::WriteAllText((Join-Path $failedRun 'Component.ctrf.json'), '{ broken')
[IO.File]::WriteAllText((Join-Path $failedRun 'Unit.ctrf.json'), '{"results":{"tests":[{"name":"A.Good","status":"passed"},{"name":"A.Bad(value: 1)","status":"failed","message":"text"},{"name":"A.Bad(value: 2)","status":"failed"},{"name":"A.Later","status":"skipped"},{"name":"A.Broken","status":"other"}]}}')
Write-ReleaseFailedTests $failedRun $failedNames 3> $null
Assert-Speed (([IO.File]::ReadAllLines($failedNames) -join '|') -eq 'A.Bad|A.Broken') 'The names of failed tests are wrong.'
Write-ReleaseFailedTests (Join-Path $work 'missing') $failedNames 3> $null
Write-ReleaseFailedTests $failedRun ''
Assert-Speed ((Get-Content -LiteralPath (Join-Path $root 'eng/release/Invoke-ReleaseTests.ps1') -Raw) -match 'if \(\$exit -ne 0\) \{ Write-ReleaseFailedTests \$run\.ResultsFolder; throw') 'The release test step no longer passes on the names of failed tests.'

# --- live PostgreSQL major version must be the tested one
function Test-Refused([scriptblock] $Action, [string] $Pattern) { try { & $Action | Out-Null; $false } catch { $_.Exception.Message -match $Pattern } }
$live19 = [pscustomobject]@{ Config = [pscustomobject]@{ Env = @('PG_MAJOR=19', 'PG_VERSION=19.0') } }
Assert-ReleasePostgresMajor $live19 'postgres:19.0-alpine3.24@sha256:aa'
Assert-Speed (Test-Refused { Assert-ReleasePostgresMajor $live19 'postgres:18.7-alpine3.24@sha256:aa' } 'runs PostgreSQL 19') 'A bundle testing PostgreSQL 18 was accepted for a live 19.'
Assert-Speed (Test-Refused { Assert-ReleasePostgresMajor ([pscustomobject]@{ Config = [pscustomobject]@{ Env = @() } }) 'postgres:19.0@sha256:aa' } 'unknown') 'An unknown live PostgreSQL version was accepted.'

# --- schema comparison: a schema raise adds exactly one schemamigrations row per version
function Invoke-SchemaCompare([string] $Name, [int] $RowsAfter) {
    $dir = Join-Path $work $Name; $null = New-Item -ItemType Directory -Path $dir
    $tables = 'appparameters', 'calendarfilterusage', 'viewsyncgroups', 'viewsyncdevices', 'viewsyncgroupstate', 'simklsyncstate'
    foreach ($side in @(@{ File = 'before'; Schema = 4; Rows = 4 }, @{ File = 'after'; Schema = 5; Rows = $RowsAfter })) {
        $lines = @("SCHEMA_VERSION|$($side.Schema)", "schemamigrations|$($side.Rows)") + @(1..4 | ForEach-Object { "MIGRATION_HISTORY|$_|m$_|c$_" }) +
            @($tables | ForEach-Object { "PREF_FINGERPRINT|$_|0|x" }) + 'RETAINED_ITEM_ENRICHMENTS|0|x'
        Set-Content -LiteralPath (Join-Path $dir "$($side.File).txt") -Value $lines
    }
    Set-Content -LiteralPath (Join-Path $dir 'restore.json') -Value '{"restoreExitCode":0,"inputPipeFailed":false,"timedOut":false,"backupSha256":"aa","backupBytes":1}'
    Set-Content -LiteralPath (Join-Path $dir 'summary.json') -Value '{"DatabaseDumpSha256":"aa","DatabaseDumpBytes":1}'
    $null = & $PythonExecutable -I (Join-Path $root 'eng/release/compare_schema_state.py') --before (Join-Path $dir 'before.txt') --after (Join-Path $dir 'after.txt') `
        --output (Join-Path $dir 'report.json') --restore-proof (Join-Path $dir 'restore.json') --backup-summary (Join-Path $dir 'summary.json') --old-schema 4 --new-schema 5 2>&1
    $LASTEXITCODE
}
Assert-Speed ((Invoke-SchemaCompare 'schema-up' 5) -eq 0) 'A schema raise failed on the new schemamigrations row.'
Assert-Speed ((Invoke-SchemaCompare 'schema-up-extra' 6) -eq 1) 'An unexpected schemamigrations row was accepted.'

# --- release gates: Browser results of the same commit, known skips, database verify, non-empty scan
. (Join-Path $root 'eng/release/ReleaseGates.ps1')
. (Join-Path $root 'eng/Harness.Common.ps1')
$gate = Join-Path $work 'gates'; $null = New-Item -ItemType Directory -Path (Join-Path $gate 'browser-tests'), (Join-Path $gate 'tests')
$commit = 'a' * 40
Set-Content -LiteralPath (Join-Path $gate 'browser-tests/Browser.ctrf.json') -Value '{"results":{"summary":{"passed":2,"failed":0,"other":0,"pending":0,"skipped":0}}}'
Assert-Speed (Test-Refused { Assert-ReleaseBrowserResults $gate $commit } 'missing') 'A release without a Browser source record passed.'
Write-HarnessBrowserSource (Join-Path $gate 'browser-tests') @{ head = $commit; clean = $true } @{ head = $commit; clean = $true } $false $false
Assert-ReleaseBrowserResults $gate $commit
Assert-Speed (Test-Refused { Assert-ReleaseBrowserResults $gate ('b' * 40) } 'release commit') 'Browser results of another commit passed.'
Write-HarnessBrowserSource (Join-Path $gate 'browser-tests') @{ head = $commit; clean = $true } @{ head = $commit; clean = $true } $true $false
Assert-Speed (Test-Refused { Assert-ReleaseBrowserResults $gate $commit } 'filtered') 'A filtered Browser run passed.'
$known = 'PremiereCalendar.IntegrationTests.FileImageCacheTests.GetOrAddAsync_ReadOnlyMetadataKeepsThePlatformCommitAndBodyPairConsistent'
$skipRows = @([pscustomobject]@{ suite = 'integration'; skipped = 1 })
Set-Content -LiteralPath (Join-Path $gate 'tests/Integration.ctrf.json') -Value "{`"results`":{`"tests`":[{`"name`":`"$known`",`"status`":`"skipped`"}]}}"
Assert-ReleaseSkippedTests $gate $skipRows 6> $null
Set-Content -LiteralPath (Join-Path $gate 'tests/Integration.ctrf.json') -Value '{"results":{"tests":[{"name":"A.Other","status":"skipped"}]}}'
Assert-Speed (Test-Refused { Assert-ReleaseSkippedTests $gate $skipRows } 'A.Other') 'An unknown skipped test passed.'
Assert-Speed (Test-Refused { Assert-ReleaseDatabaseVerify $gate 4 } 'missing') 'A missing database verify passed.'
Set-Content -LiteralPath (Join-Path $gate 'smoke-database-verify.json') -Value '{"CurrentVersion":4,"IsHealthy":true}'
Assert-ReleaseDatabaseVerify $gate 4
Assert-Speed (Test-Refused { Assert-ReleaseDatabaseVerify $gate 5 } 'database verify') 'A database verify at another schema passed.'
Assert-ReleaseTrivyCoverage ([pscustomobject]@{ Results = @([pscustomobject]@{ Class = 'os-pkgs' }, [pscustomobject]@{ Class = 'lang-pkgs' }) })
Assert-Speed (Test-Refused { Assert-ReleaseTrivyCoverage ([pscustomobject]@{ Results = $null }) } 'empty') 'An empty vulnerability report passed.'

# --- an unhealthy stack container fails the verification after a bounded wait
$script:Health = 'unhealthy'
function Invoke-ReleaseApi { param([string] $Path) [pscustomobject]@{ State = [pscustomobject]@{ Status = 'running'; Health = [pscustomobject]@{ Status = $script:Health } } } }
Assert-Speed (Test-Refused { Wait-ReleaseContainerHealthy -Container 'backup' -TimeoutSeconds 1 -DelaySeconds 1 } 'not running and healthy') 'An unhealthy backup container passed.'
$script:Health = 'healthy'
Wait-ReleaseContainerHealthy -Container 'backup' -TimeoutSeconds 1
Remove-Item Function:\Invoke-ReleaseApi

# --- a lost stack-update reply: the activation record is completed from the live state only when it matches
$lostContext = [pscustomobject]@{ Config = [pscustomobject]@{ stackId = 20; expectedStackRevision = 32 }; Installed = (Join-Path $work 'installed') }
$lostRequest = [pscustomobject]@{ attemptTag = 't'; SourceRevision = 's'; ImageConfigurationDigest = 'sha256:new'; PreviousImageConfigurationDigest = 'sha256:old'; ActivationRequestedUtc = 'u' }
$script:Revision = 32; $script:Pin = 'sha256:old'
function Invoke-ReleaseApi { param([string] $Path)
    if ($Path -like '*/file') { [pscustomobject]@{ StackFileContent = "image: $($script:Pin)" } } else { [pscustomobject]@{ Id = 20; StackFileVersion = $script:Revision; Status = 1; UpdateDate = 2 } } }
Assert-Speed ($null -eq (Complete-ReleaseActivation $lostContext $lostRequest) -and -not (Test-Path (Join-Path $lostContext.Installed 'activation.json'))) 'An unapplied update was recorded as activated.'
$script:Revision = 33; $script:Pin = 'sha256:new'
$null = Complete-ReleaseActivation $lostContext $lostRequest
Assert-Speed ((Read-Json (Join-Path $lostContext.Installed 'activation.json')).StackFileVersion -eq 33) 'The applied update was not completed from the live state.'
Remove-Item Function:\Invoke-ReleaseApi

# --- Initialize-Release: no secret as required setting, scanner images pinned by digest
function Invoke-InitializePlan([string] $Key) {
    $text = (& $pwshExe -NoProfile -File (Join-Path $root 'eng/release/Initialize-Release.ps1') -Version 9.9.9 -ExpectedOldVersion 9.9.8 `
        -ExpectedOldDigest ('sha256:' + ('a' * 64)) -ExpectedStackRevision 1 -BundleRoot (Join-Path $work 'init') -RequiredSettingKey $Key -RequiredSettingValue x -WhatIf 2>&1) -join "`n"
    [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text }
}
Assert-Speed ((Invoke-InitializePlan 'Sources.Trakt.Enabled').Exit -eq 0) 'An ordinary required setting was refused.'
foreach ($secret in 'Sources.Tmdb.BearerToken', 'Sources.Simkl.ClientSecret', 'Sources.Omdb.ApiKey', 'Sources.Trakt.ClientId') {
    $plan = Invoke-InitializePlan $secret
    Assert-Speed ($plan.Exit -ne 0 -and $plan.Text -match 'looks like a secret') "The secret setting $secret was accepted."
}
$initialize = Get-Content -LiteralPath (Join-Path $root 'eng/release/Initialize-Release.ps1') -Raw
Assert-Speed ([regex]::Matches($initialize, "'(aquasec/trivy|anchore/syft):[^'@]+@sha256:[0-9a-f]{64}'").Count -eq 2) 'The scanner images are not pinned by digest.'

# --- closure: an interrupted copy resumes, a different file is refused, only labelled restore resources are removed
$closed = Join-Path $work 'closed'; $nas = Join-Path $work 'nas'; $null = New-Item -ItemType Directory -Path $closed, $nas
Set-Content -LiteralPath (Join-Path $closed 'a.txt') -Value 'evidence'
Set-Content -LiteralPath (Join-Path $closed 'SHA256SUMS') -Value "$(Get-FileSha256 (Join-Path $closed 'a.txt'))  a.txt"
Set-Content -LiteralPath (Join-Path $nas 'a.txt.partial') -Value 'evid'
Copy-ReleaseArtifacts $closed $nas @(Get-ReleaseChecksummedFiles $closed)
Assert-Speed ((Get-FileSha256 (Join-Path $nas 'a.txt')) -eq (Get-FileSha256 (Join-Path $closed 'a.txt')) -and -not (Test-Path (Join-Path $nas 'a.txt.partial'))) 'An interrupted copy did not resume.'
Set-Content -LiteralPath (Join-Path $nas 'a.txt') -Value 'other'
Assert-Speed (Test-Refused { Copy-ReleaseArtifacts $closed $nas @('a.txt') } 'refusing to overwrite') 'A different NAS file was overwritten.'
Set-Content -LiteralPath (Join-Path $closed 'a.txt') -Value 'changed'
Assert-Speed (Test-Refused { Get-ReleaseChecksummedFiles $closed } 'changed or is missing') 'A changed closed bundle was accepted.'
$script:Removed = [Collections.Generic.List[string]]::new()
function Invoke-ReleaseDockerClient { param([string[]] $DockerArguments, [double] $CallLimit, [switch] $CaptureOutput, $StandardErrorWriter)
    $label = if ($DockerArguments[0] -eq 'container') { 'restore-mine' } else { 'restore-other' }
    [pscustomobject]@{ ExitCode = 0; Output = "id-$($DockerArguments[0]) $label`n" } }
function Invoke-LocalDocker { $script:Removed.Add($args -join ' ') }
$report = @(Remove-ReleaseRestoreResources ([pscustomobject]@{ BundleName = 'mine'; Prefix = 'p' }))
Assert-Speed (($script:Removed -join ';') -ceq 'rm -f id-container' -and ($report -join ';') -like '*Not removed (label is not restore-mine): network p_restore_net*') 'Restore cleanup touched a resource without this bundle''s label or did not name it.'
Remove-Item Function:\Invoke-ReleaseDockerClient, Function:\Invoke-LocalDocker
# The normal (not resumed) closure must reach the cleanup too: a top-level statement, not one inside the resume branch.
$closure = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'eng/release/Close-Release.ps1'), [ref] $null, [ref] $null)
Assert-Speed (@($closure.EndBlock.Statements | Where-Object { $_.Extent.Text -ceq 'Complete-Closure' }).Count -eq 1) 'A normal closure leaves the restore container and network running.'

Remove-Item -LiteralPath $work -Recurse -Force
Write-Host "$count release speed checks passed."
