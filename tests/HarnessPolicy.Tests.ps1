#Requires -Version 7.0
# Enforces the harness speed and test-minimisation policy so a new session cannot silently fall back to slow or
# redundant paths: source mounts go through the verified ext4 mirror, identical passing runs are reused, change-aware
# validation narrows tests, release steps 2-7 run through Invoke-LocalGates, and AGENTS.md keeps teaching all of it.
# No WSL, Docker, SDK or network is used; plans are evaluated with -Plan only.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$count = 0
function Assert-Policy([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "Harness policy violated: $Message" }
    $script:count++
}
function Read-Repo([string] $Relative) { [IO.File]::ReadAllText((Join-Path $root $Relative)) }

# 1. No script may bind-mount the Windows checkout (/mnt/<drive> or the converted checkout path) as build/test source.
#    Allowed /src sources: the mirror variable ($pc_src / __SRC__) and WSL-native staging folders.
#    Compose receives its source path from the same helper.
$sourceMount = [regex] '-v\s+(?<source>[^\s]+?):/src(?=[\s:"''`]|$)'
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root 'eng') -Recurse -File -Include '*.ps1', '*.sh') {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    foreach ($match in $sourceMount.Matches([IO.File]::ReadAllText($file.FullName))) {
        $source = $match.Groups['source'].Value
        $allowed = $source -match 'pc_src|__SRC__|\$\(ConvertTo-ShellQuoted \$staging\)'
        Assert-Policy $allowed "$relative mounts '$source' as /src; build and test sources must come from the verified ext4 mirror (Sync in eng/Harness.Common.ps1)."
    }
    Assert-Policy (-not ([IO.File]::ReadAllText($file.FullName) -match '/mnt/[a-z]/[^\s"'']*:/src')) "$relative bind-mounts a /mnt/<drive> path as /src."
}
Assert-Policy ((Read-Repo 'compose.dev.yaml') -match '\$\{PREMIERECALENDAR_SOURCE_DIR:[^}]+\}:/src:ro') 'Compose must mount its helper-selected source read-only.'
# The mirror copies regular files only, so a tracked symlink would silently be missing from builds.
$trackedLinks = @(& git -C $root ls-files -s | Where-Object { $_ -match '^120000 ' })
Assert-Policy ($trackedLinks.Count -eq 0) "Tracked symlinks are not supported by the source mirror: $($trackedLinks -join ', ')"

$env:PC_HARNESS_LANE = 'Wsl'   # the WSL helpers' plans are checked on every host (the native lane is checked in 2b)
# 2. Defaults of the WSL helpers: mirror source and the passing-result cache (plans only; no WSL is invoked).
$testPlan = & (Join-Path $root 'eng/Test-WithPostgres.ps1') -Project Unit -Plan
Assert-Policy ($testPlan.SourceMount -eq 'Mirror') 'Test-WithPostgres no longer defaults to the ext4 source mirror.'
Assert-Policy ([string]$testPlan.SourceStorage -like 'wsl:*mirror*') 'Test-WithPostgres plan does not report the mirror storage.'
$testText = Read-Repo 'eng/Test-WithPostgres.ps1'
Assert-Policy ($testText -match '\[switch\]\s*\$NoCache' -and $testText -match 'REUSED passing results') 'Test-WithPostgres lost the passing-result cache (or its -NoCache opt-out).'
$rosterPlan = & (Join-Path $root 'eng/Test-WithPostgres.ps1') -Plan
Assert-Policy ($testPlan.Cpus -eq 'auto' -and $testPlan.BuildMaxCpuCount -eq 'auto' -and $testPlan.TimeoutSeconds -eq 1500 -and $rosterPlan.TimeoutSeconds -eq 3300) 'Test-WithPostgres lost the auto budget or the suite-scaled deadline.'
$checkPlan = & (Join-Path $root 'eng/wsl-docker.ps1') check -Project App -Plan
Assert-Policy ([string]$checkPlan.Command -match '__SRC__|pc_src' -and [string]$checkPlan.Command -match 'maxcpucount:\$pc_budget') 'wsl-docker check no longer builds from the mirror with the auto budget.'

$env:PC_HARNESS_LANE = $null
# 2b. The macOS/Linux lane is NATIVE feedback only: never WSL/Docker, never part of a release, never claimed as acceptance.
. (Join-Path $root 'eng/Harness.Common.ps1')
Assert-Policy ((Resolve-HarnessHostLane 'Auto' $false) -eq 'Native' -and (Resolve-HarnessHostLane 'Auto' $true) -eq 'Wsl') 'The host lane decision changed: Windows must use WSL, other hosts the native lane.'
# A dotnet home of its own makes the first run add its tools folder to the PATH of the computer.
foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $root 'eng') -Recurse -File -Include '*.ps1', '*.sh') + @(Get-Item -LiteralPath (Join-Path $root 'compose.dev.yaml'))) {
    $content = Get-Content -LiteralPath $file.FullName -Raw
    if ($content -match 'DOTNET_CLI_HOME\s*[=:]') {
        Assert-Policy ($content -match 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH\s*[=:]\s*[''"]?false') "$($file.Name) sets DOTNET_CLI_HOME and may add a folder to the user PATH."
    }
}
$nativePlan = & (Join-Path $root 'eng/Test-WithPostgres.ps1') -Lane Native -Project Unit -Plan
Assert-Policy ($nativePlan.Lane -eq 'native' -and $nativePlan.Acceptance -match 'feedback only' -and $nativePlan.Acceptance -match 'container builder') 'The native lane no longer states that it is feedback only.'
Assert-Policy ($null -eq $nativePlan.PSObject.Properties['WslDistribution'] -and $null -eq $nativePlan.PSObject.Properties['DevImage']) 'The native lane plan reports WSL/Docker resources.'
$nativeStart = $testText.IndexOf('if ($hostLane -eq ''Native'')'); $nativeEnd = $testText.IndexOf("`n" + 'if ($Plan) {', $nativeStart)
$nativeBlock = if ($nativeStart -ge 0 -and $nativeEnd -gt $nativeStart) { $testText.Substring($nativeStart, $nativeEnd - $nativeStart) } else { '' }
Assert-Policy ($nativeBlock.Length -gt 500 -and $nativeBlock -notmatch 'Invoke-HarnessMirroredWsl|ConvertTo-WslPath|Invoke-HarnessWsl|Assert-HarnessWslRunning|wsl\.exe|docker\s+(run|exec|create|network|info|image)') 'The native lane block uses WSL or Docker.'
Assert-Policy ($nativeBlock -match "Browser" -and $nativeBlock -match 'Invoke-HarnessWithNativePostgres') 'The native lane lost the Browser refusal or the throwaway PostgreSQL wrapper.'
foreach ($releaseScript in Get-ChildItem -LiteralPath (Join-Path $root 'eng/release') -Recurse -File -Include '*.ps1', '*.py', '*.sh') {
    Assert-Policy (([IO.File]::ReadAllText($releaseScript.FullName)) -notmatch 'Lane\s+Native|Resolve-HarnessHostLane|Invoke-HarnessWithNativePostgres|Get-HarnessNativePlatform|-PostgresBin') "$($releaseScript.Name) uses the native feedback lane; release acceptance stays on the Windows/WSL container builder."
}
# The release and wsl-docker parameter sets (WSL distribution, dev image, volumes) are refused by the native lane.
$refused = $false
try { & (Join-Path $root 'eng/Test-WithPostgres.ps1') -Lane Native -WslDistribution Ubuntu-24.04 -Plan | Out-Null } catch { $refused = $true }
Assert-Policy $refused 'A release-style (WSL) parameter set was accepted by the native lane.'

# 3. Change-aware validation narrows tests and never adds a redundant app build before a test run.
. (Join-Path $root 'eng/StaticChecks.Common.ps1')
Assert-Policy ([bool](Get-Command Get-TestImpact -ErrorAction SilentlyContinue)) 'Invoke-Validation lost test impact selection.'
$validationText = Read-Repo 'eng/Invoke-Validation.ps1'
Assert-Policy ($validationText -match 'FullSuites' -and $validationText -match 'Get-TestImpact|TestImpact') 'Invoke-Validation no longer narrows tests by impact by default.'
$appAndSuites = @(Get-AppFollowUpCommands ([pscustomobject]@{ BuildApp = $true; Suites = @('Unit') }) $root)
Assert-Policy (@($appAndSuites | Where-Object { ($_.Arguments -join ' ') -match '^check -Project App$' }).Count -eq 0) 'A separate App build runs before a test run that already compiles the app.'

# 4. Release: steps 2-7 through the orchestrator, release tests record result reuse, candidates default to auto.
Assert-Policy (Test-Path -LiteralPath (Join-Path $root 'eng/release/Invoke-LocalGates.ps1')) 'Invoke-LocalGates.ps1 is missing.'
$releaseTests = Read-Repo 'eng/release/Invoke-ReleaseTests.ps1'
Assert-Policy ($releaseTests -match 'reusedResults') 'The release test receipt does not record result reuse.'
# The release test step always executes its own run on the WSL lane: -NoCache and -Lane Wsl reach the runner (also its plan),
# a REUSED line fails the step, reusedResults is false by construction, and postgresCpus comes from the PC_TEST_BUDGET line.
Assert-Policy ($releaseTests -match "-File \`$testScript -NoCache -Lane Wsl " -and $releaseTests -match "Lane = 'Wsl'; NoCache = \`$true") 'The release test step does not pass -NoCache and -Lane Wsl to Test-WithPostgres.ps1.'
Assert-Policy ($releaseTests -match "\^REUSED passing results from" -and $releaseTests -match 'reusedResults = \$false') 'The release test step does not fail on REUSED results or record reusedResults as false.'
Assert-Policy ($releaseTests -match 'postgresCpus=\(\\d\+\)' -and $releaseTests -notmatch 'postgresCpus = 2') 'The release test receipt hard-codes postgresCpus instead of reading PC_TEST_BUDGET.'
# Only verified, reproducible runs are cached (and only within one UTC day).
Assert-Policy ($testText -match '\$cacheEnabled = -not \$NoCache -and -not \$NoBuild -and -not \$FreshBuild -and \$SourceMount -eq ''Mirror''' -and $testText -match '-not \$NoCache -and -not \$NoBuild -and -not \$FreshBuild\r?\n' -and ([regex]::Matches($testText, 'Test-HarnessSourceUnchanged')).Count -eq 2) 'The result cache is not limited to verified sources (mirror, no -NoBuild/-FreshBuild, source re-hashed before the build and after the run).'
# Cleanup bounds: per-call limit 45 s, guest grace 300 s, release docker-info probe 120 s.
Assert-Policy ($testText -match 'timeout --kill-after=1s 45s docker' -and $testText -notmatch 'timeout --kill-after=1s 18s' -and $testText -match '\$cleanupGraceSeconds = \[Math\]::Min\(300, \[Math\]::Max\(30') 'The bounded test cleanup lost its 45 s per-call limit or 300 s guest grace.'
Assert-Policy ((Read-Repo 'eng/Wsl.Transport.ps1') -match 'ValidateRange\(15, 300\)\]\[int\] \$CleanupGraceSeconds' -and (Read-Repo 'eng/release/ReleaseCommon.ps1') -match "\@\('info'\) -CallLimit 120") 'The transport grace range or the release docker-info probe limit changed.'
Assert-Policy ((Read-Repo 'eng/release/Invoke-Candidate.ps1') -match "\`$Jobs = 'auto'") 'Invoke-Candidate no longer defaults to the auto budget.'

# Release bundle evidence excludes the test hosts' runtime data; the Trivy DB age check fails closed on a failing find.
Assert-Policy ($releaseTests -match "Name -cne 'local-data'") 'Invoke-ReleaseTests copies local-data (runtime data and logs of the test hosts) into the bundle.'
$scansText = Read-Repo 'eng/release/Invoke-Scans.ps1'
Assert-Policy ($scansText -match 'stale=`\$\(find .*-mmin \+300\) \|\| stale=find-failed' -and $scansText -notmatch '-n `"`\$\(find') 'The Trivy DB age check ignores a failing find.'
# Every gate step has a deadline.
Assert-Policy ((Read-Repo 'eng/release/Invoke-LocalGates.ps1') -match 'StepDeadlineSeconds' -and (Read-Repo 'eng/release/Invoke-LocalGates.ps1') -match 'Stop-StepAtDeadline') 'Invoke-LocalGates lost its per-step deadline.'

# 5. A new session learns the policy: AGENTS.md (loaded natively by Codex and Claude Code) must keep these rules.
$agents = (Read-Repo 'AGENTS.md') -replace '\s+', ' '
foreach ($phrase in @('Invoke-Validation.ps1 -Changed', 'Invoke-StaticChecks.ps1', 'Invoke-LocalGates', 'ext4 source mirror', 'NoCache', 'impact', 'once per release candidate', 'auto', 'release gates always run their own tests with `-NoCache`')) {
    Assert-Policy ($agents.Contains($phrase)) "AGENTS.md no longer mentions '$phrase'."
}

Write-Host "$count harness policy checks passed; no WSL, Docker or SDK was used."
