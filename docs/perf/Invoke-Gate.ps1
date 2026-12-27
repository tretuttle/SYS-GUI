<#
.SYNOPSIS
Runs the regression gate of the runner and the client and prints one result table.

.DESCRIPTION
Level Unit starts no SysHub.exe. It is safe on a desktop that someone is using. It also builds the
WinUI app, because the tests compile only the service files that the test project links.
Level Full adds the steps that start live runners: the integration tests and the benches over the
named pipe. Run it only on a machine or virtual machine that nobody is using.

Each step writes its output to a log file in OutDir. A step fails when its command cannot start or
exits with a code other than 0. The test, bench and app build steps also fail when their log lacks
the line that proves work was done, such as a test count above 0. The two clippy steps, the release
build and the UI start bench are judged by their exit code only. The script exits with code 1 when a
step fails, or when it leaves more SysHub.exe or fake_tool.exe processes alive than it found.

Level Full does not run the elevated tests. Start it from an elevated shell and add the feature
build by hand for those. With -RequireLiveSuite the integration tests fail when the Sysinternals
Suite is not installed. Without it they skip their live parts and still pass.

.EXAMPLE
pwsh docs\perf\Invoke-Gate.ps1
pwsh docs\perf\Invoke-Gate.ps1 -Level Full -RequireLiveSuite -Jobs 8
pwsh docs\perf\Invoke-Gate.ps1 -SelfTest
#>
[CmdletBinding()]
param(
	[ValidateSet('Unit', 'Full')] [string] $Level = 'Unit',
	[ValidateRange(1, 64)] [int] $Jobs = 2,
	[string] $OutDir,
	[switch] $RequireLiveSuite,
	[switch] $SelfTest
)

$ErrorActionPreference = 'Continue'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$crate = Join-Path $repo 'native\syshub-runner'
$testProject = 'tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj'

function Invoke-Step {
	param([hashtable] $Step, [string] $LogDir)
	$log = Join-Path $LogDir ("{0}.log" -f ($Step.Name -replace '[^A-Za-z0-9]+', '-'))
	Remove-Item -LiteralPath $log -ErrorAction SilentlyContinue
	$clock = [System.Diagnostics.Stopwatch]::StartNew()
	$global:LASTEXITCODE = $null
	Push-Location $Step.Dir
	try {
		& $Step.Exe @($Step.Args) *>&1 | Out-File -LiteralPath $log -Encoding utf8
	}
	catch {
		"could not start {0}: {1}" -f $Step.Exe, $_.Exception.Message | Out-File -LiteralPath $log -Encoding utf8
	}
	finally {
		Pop-Location
	}
	$code = $LASTEXITCODE
	# An empty log reads as $null, and $null -notmatch is not true, so the text is made a string first.
	$text = if (Test-Path -LiteralPath $log) { "$(Get-Content -LiteralPath $log -Raw)" } else { '' }
	$result = if ($null -eq $code) { 'FAIL (did not start)' }
	elseif ($code -ne 0) { "FAIL ($code)" }
	elseif ($Step.Require -and $text -notmatch $Step.Require) { 'FAIL (no work found)' }
	else { 'pass' }
	[pscustomobject]@{
		Step    = $Step.Name
		Result  = $result
		Seconds = [math]::Round($clock.Elapsed.TotalSeconds)
		Counts  = ([regex]::Matches($text, $Step.Counts) | ForEach-Object Value | Select-Object -Last 6) -join '; '
		Log     = $log
	}
}

function Get-Steps {
	param([string] $Level, [int] $Jobs, [string] $LogDir)
	# Every test target must report at least one test, and no round of the end-to-end bench may be skipped.
	$cargoTests = @{ Counts = 'test result: \w+\. \d+ passed; \d+ failed'; Require = '(?s)\A(?!.*ok\. 0 passed).*test result: ok\. [1-9]' }
	$dotnetTests = @{ Counts = '(Passed|Failed)!\s+- Failed:\s+\d+, Passed:\s+\d+'; Require = 'Passed!\s+- Failed:\s+0, Passed:\s+[1-9]' }
	$microBench = @{ Counts = 'checks=\d+ errors=\d+'; Require = 'checks=[1-9]\d* errors=0' }
	$e2eBench = @{ Counts = 'errors=\d+ skipped=\d+'; Require = '(?s)\A(?!.*skipped=[1-9]).*errors=0' }
	$bench = @{ Counts = 'errors[=:] ?\d+' }
	$lint = @{ Counts = '(?m)^error|^warning: unused' }
	$build = @{ Counts = '\d+ Warning\(s\)|\d+ Error\(s\)|: error [A-Z]+\d+'; Require = '0 Error\(s\)' }
	$fakeScenarios = 'cold_start', 'discovery', 'rpc_roundtrip', 'stream_throughput', 'monitor_processes_fake', 'monitor_connections_fake' |
		ForEach-Object { '--scenario', $_ }
	$steps = @(
		$lint + @{ Level = 'Unit'; Name = 'clippy'; Dir = $crate; Exe = 'cargo'
			Args = 'clippy', '--locked', '--all-targets', '-j', $Jobs, '--', '-D', 'warnings' }
		$lint + @{ Level = 'Unit'; Name = 'clippy, elevated test feature'; Dir = $crate; Exe = 'cargo'
			Args = 'clippy', '--locked', '--all-targets', '--features', 'test-elevated-custom-dir', '-j', $Jobs, '--', '-D', 'warnings' }
		$cargoTests + @{ Level = 'Unit'; Name = 'rust unit and parser tests'; Dir = $crate; Exe = 'cargo'
			Args = 'test', '--release', '--locked', '-j', $Jobs, '--lib', '--bins', '--test', 'parsers_and_decode', '--test', 'trust_rule', '--test', 'ux_inspect_acquire', '--test', 'perf_regressions', '--', '--test-threads=1' }
		$microBench + @{ Level = 'Unit'; Name = 'micro bench self-checks'; Dir = $crate; Exe = 'cargo'
			Args = 'bench', '--locked', '-j', $Jobs, '--bench', 'micro_hotpath', '--', '--label', 'gate', '--json-out', (Join-Path $LogDir 'micro.jsonl') }
		$lint + @{ Level = 'Unit'; Name = 'release build'; Dir = $crate; Exe = 'cargo'
			Args = 'build', '--release', '--locked', '-j', $Jobs, '--example', 'fake_tool', '--bin', 'SysHub' }
		$dotnetTests + @{ Level = 'Unit'; Name = 'dotnet tests, Debug'; Dir = $repo; Exe = 'dotnet'
			Args = 'test', $testProject, "-m:$Jobs", '--nologo', '-v', 'q' }
		$dotnetTests + @{ Level = 'Unit'; Name = 'dotnet tests, Release'; Dir = $repo; Exe = 'dotnet'
			Args = 'test', $testProject, '-c', 'Release', "-m:$Jobs", '--nologo', '-v', 'q' }
		$build + @{ Level = 'Unit'; Name = 'app build, headless capture'; Dir = $repo; Exe = 'dotnet'
			Args = 'build', 'SysinternalsHub.csproj', '-c', 'Release', '-p:EnableHeadlessCapture=true', "-m:$Jobs", '--nologo', '-v', 'm' }
		$build + @{ Level = 'Unit'; Name = 'app build, Release'; Dir = $repo; Exe = 'dotnet'
			Args = 'build', 'SysinternalsHub.csproj', '-c', 'Release', "-m:$Jobs", '--nologo', '-v', 'm' }
		$cargoTests + @{ Level = 'Full'; Name = 'integration tests'; Dir = $crate; Exe = 'cargo'
			Args = 'test', '--release', '--locked', '-j', $Jobs, '--test', 'runner_integration', '--', '--test-threads=1' }
		$e2eBench + @{ Level = 'Full'; Name = 'end-to-end bench, fake tools'; Dir = $crate; Exe = 'cargo'
			Args = @('bench', '--locked', '-j', $Jobs, '--bench', 'e2e_runner', '--') + $fakeScenarios + @('--json-out', (Join-Path $LogDir 'e2e.jsonl')) }
	)
	if (Test-Path (Join-Path $crate 'benches\ui_spawn.rs')) {
		$steps += $bench + @{ Level = 'Full'; Name = 'UI start bench'; Dir = $crate; Exe = 'cargo'
			Args = 'bench', '--locked', '-j', $Jobs, '--bench', 'ui_spawn' }
	}
	$steps | Where-Object { $Level -eq 'Full' -or $_.Level -eq 'Unit' }
}

function Invoke-Gate {
	param([hashtable[]] $Steps, [string] $LogDir)
	New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
	$results = @(foreach ($step in $Steps) {
			Write-Host ("running: {0}" -f $step.Name)
			Invoke-Step -Step $step -LogDir $LogDir
		})
	$results | Format-Table Step, Result, Seconds, Counts -AutoSize -Wrap | Out-String -Width 200 | Write-Host
	$results | ConvertTo-Json | Out-File -LiteralPath (Join-Path $LogDir 'summary.json') -Encoding utf8
	Write-Host ("logs: {0}" -f $LogDir)
	$results
}

function Get-GateExitCode {
	param([object[]] $Results)
	if ($Results.Count -eq 0 -or @($Results | Where-Object { $_.Result -ne 'pass' }).Count -gt 0) { 1 } else { 0 }
}

if ($SelfTest) {
	$dir = Join-Path ([System.IO.Path]::GetTempPath()) ("syshub-gate-selftest-{0}" -f $PID)
	$counts = 'checks=\d+ errors=\d+|test result: \w+\. \d+ passed; \d+ failed'
	$fake = @(
		@{ Name = 'passes'; Dir = $repo; Exe = 'cmd'; Args = '/d', '/c', 'echo checks=3 errors=0'; Counts = $counts; Require = 'checks=[1-9]\d* errors=0' }
		@{ Name = 'fails with 3'; Dir = $repo; Exe = 'cmd'; Args = '/d', '/c', 'echo test result: FAILED. 1 passed; 2 failed& exit 3'; Counts = $counts }
		@{ Name = 'does not start'; Dir = $repo; Exe = 'no-such-command-for-the-gate-self-test'; Args = @(); Counts = $counts }
		@{ Name = 'exits 0 without work'; Dir = $repo; Exe = 'cmd'; Args = '/d', '/c', 'echo test result: ok. 0 passed; 0 failed'; Counts = $counts; Require = 'test result: ok\. [1-9]\d* passed' }
		@{ Name = 'exits 0 and prints nothing'; Dir = $repo; Exe = 'cmd'; Args = '/d', '/c', 'exit 0'; Counts = $counts; Require = 'test result: ok\. [1-9]\d* passed' }
	)
	$results = Invoke-Gate -Steps $fake -LogDir $dir
	$expected = 'pass', 'FAIL (3)', 'FAIL (did not start)', 'FAIL (no work found)', 'FAIL (no work found)'
	$ok = (($results.Result -join '|') -eq ($expected -join '|')) `
		-and $results[0].Counts -eq 'checks=3 errors=0' `
		-and $results[1].Counts -eq 'test result: FAILED. 1 passed; 2 failed' `
		-and (Get-GateExitCode $results) -eq 1 `
		-and (Get-GateExitCode @($results[0])) -eq 0 `
		-and (Get-GateExitCode @()) -eq 1
	Remove-Item -Recurse -Force $dir
	if (-not $ok) { Write-Host 'self-test FAILED'; exit 1 }
	Write-Host 'self-test passed: a passing step, a failing step, a step that cannot start, a step without work and a silent step were told apart'
	exit 0
}

$commit = "$(& git -C $repo rev-parse --short HEAD)".Trim()
if (-not $commit) {
	Write-Host 'git did not name the commit of this checkout'
	exit 1
}
if (-not $OutDir) {
	$OutDir = Join-Path ([System.IO.Path]::GetTempPath()) ("syshub-gate-{0}-{1}" -f $commit, $Level.ToLower())
}
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
if ($Level -eq 'Full') {
	Write-Host 'Level Full starts live SysHub.exe processes. Use a desktop that nobody is using.'
}
if ($RequireLiveSuite) {
	if ($Level -ne 'Full') {
		Write-Host '-RequireLiveSuite only applies to level Full, which runs the integration tests'
		exit 2
	}
	$env:SYSHUB_REQUIRE_LIVE_SUITE = '1'
}
# The count patterns expect the English output of the dotnet CLI.
$env:DOTNET_CLI_UI_LANGUAGE = 'en'
$runners = "Name='SysHub.exe' OR Name='fake_tool.exe'"
$before = @(Get-CimInstance Win32_Process -Filter $runners).Count
Write-Host ("gate level {0} at commit {1}, {2} build jobs" -f $Level, $commit, $Jobs)
$results = Invoke-Gate -Steps (Get-Steps -Level $Level -Jobs $Jobs -LogDir $OutDir) -LogDir $OutDir
$left = @(Get-CimInstance Win32_Process -Filter $runners).Count
Write-Host ("SysHub.exe and fake_tool.exe processes alive: {0} before, {1} after" -f $before, $left)
if ($left -gt $before) {
	Write-Host 'the gate left runner processes behind'
	exit 1
}
exit (Get-GateExitCode $results)
