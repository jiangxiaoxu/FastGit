#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Exe,
	[Parameter(Mandatory)][string]$Git,
	[int]$Seed = 20261213,
	[ValidateRange(1, [int]::MaxValue)][int]$Steps = 60
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$helpers = "$PSScriptRoot/Commands.ps1"
. $helpers
$client = (Get-Item -LiteralPath $Exe).FullName
$root = [IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($client))
$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if ([IO.Path]::GetFileName($client) -ne 'git.exe' -or ![IO.File]::Exists($Exe)) {
	throw 'Stress requires -Exe <FastGit portable>/cmd/git.exe and -Git <reference git.exe>'
}
$Git = (Get-Item -LiteralPath $Git).FullName
$random = [Random]::new($Seed)
$status = @('--no-optional-locks', 'status', '--porcelain=v2', '-z')
$comparisons = 0
$incrementalChecks = 0
$step = 0
$action = 'setup'

function Invoke-ReferenceGit([string[]]$Arguments, [int]$ExpectedExit = 0) {
	Invoke-Program $Git $Arguments -Environment @{ FASTGIT_BYPASS = '1' } `
		-ExpectedExit $ExpectedExit
}

function Get-IndexState {
	$stamp = [IO.File]::GetLastWriteTimeUtc($index).Ticks
	"$stamp $([Convert]::ToBase64String([IO.File]::ReadAllBytes($index)))"
}

function Assert-StatusTrace([string]$Trace, [switch]$CompleteRebuild) {
	$events = [IO.File]::ReadLines($Trace) | ConvertFrom-Json -AsHashtable
	$commands = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -eq 'status' })
	$prints = @($events | Where-Object {
		$_.event -eq 'region_enter' -and $_['category'] -eq 'status' -and $_['label'] -eq 'print'
	})
	if ($commands.Count -ne 1 -or $prints.Count -ne 1 -or $commands[0].sid -cne $prints[0].sid) {
		throw "Expected Git to run status and print once. Commands=$($commands.Count) prints=$($prints.Count)"
	}
	if ($CompleteRebuild -and ($events | Where-Object {
		$_.sid -ceq $commands[0].sid -and $_['category'] -ceq 'fastgit' -and $_['key'] -ceq 'rebuild_bypass'
	})) {
		# The worker seeds only the first mode. Finish that job before
		# asking the next Git process to supply the other directory view.
		Assert-RebuildTrace $Trace
		$done = Get-Stats -Wait
		if (!$done.running -or !$done.rebuildsCompleted -or $done.rebuildsFailed) {
			throw "Status rebuild failed during $action. $done"
		}
	}
}

function Assert-HotReads($Before, $After, [string[]]$Traces) {
	$count = $Traces.Count
	if (!$After.watching -or $After.pid -ne $Before.pid -or
		$After.baselineStarts -ne $Before.baselineStarts -or
		$After.directoryHits -ne $Before.directoryHits + $Count -or
		$After.directoryRefreshes -ne $Before.directoryRefreshes -or
		($Before.journal -and $Before.cleanEntries -and
			$After.trackedHits -ne $Before.trackedHits + $Count)) {
		$stats = @($Before, $After) | ConvertTo-Json -Compress
		throw "Expected $Count reads to reuse unchanged data. $stats"
	}
	foreach ($trace in $Traces) {
		if ((Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
			throw 'Git did not restore the complete directory view on a hot read'
		}
	}
}

function Assert-ParallelStatus([hashtable]$Expected, [switch]$Retried) {
    if ($Expected.all.Stdout.Length -le 128KB -or $Expected.normal.Stdout.Length -ge 128KB) {
        throw 'Expected both large and small status responses'
    }
    $before = Get-Stats
	$initial = Get-IndexState
    $clients = 8
    $gate = [Threading.Barrier]::new($clients)
    try {
        # 所有 runspace 就绪后同时启动 CLI. 每个进程仍用相同的隔离环境和原始字节读取器.
        $results = @(1..$clients | ForEach-Object -ThrottleLimit $clients -Parallel {
            $ErrorActionPreference = 'Stop'
            $sandbox = $using:sandbox
            $repo = $using:repo
            $helpers = $using:helpers
            . $helpers
            $mode = if ($_ % 2) { 'all' } else { 'normal' }
            $arguments = $using:status + @("--untracked-files=$mode")
            $gate = $using:gate
            if (!$gate.SignalAndWait(15000)) { throw 'Parallel client barrier timed out' }
			$trace = "$sandbox/$([guid]::NewGuid()).jsonl"
			$actual = Invoke-Program $using:client $arguments -ExpectedExit -1 `
				-Environment @{ GIT_TRACE2_EVENT = $trace }
			[pscustomobject]@{ Client = $_; Mode = $mode; Actual = $actual; Trace = $trace }
        })
    } finally {
        $gate.Dispose()
    }
    if ($results.Count -ne $clients) { throw "Only $($results.Count) of $clients clients completed" }
	if ((Get-IndexState) -cne $initial) { throw 'Parallel status clients modified the index' }
    foreach ($result in $results) {
        Assert-ProgramEqual $result.Actual $Expected[$result.Mode] "client $($result.Client) $($result.Mode)"
		Assert-StatusTrace $result.Trace
        $script:comparisons++
    }
    $after = Get-Stats
	if ($after.overflows -gt $before.overflows) {
		Assert-Recovery $before $after
		if ($Retried) { throw 'Repeated gaps during parallel reads' }
		Assert-ParallelStatus $Expected -Retried
		return
	}
	Assert-HotReads $before $after $results.Trace
}

function Assert-Status([switch]$PassThru, [switch]$NormalFirst, [hashtable]$Traces) {
	$initial = Get-IndexState
    $expected = @{}
    # 两种模式轮流先查. 修改后不 sleep, 不轮询等结果收敛, 不让 Git 预先刷新索引.
	$modes = if ($NormalFirst -or $step % 2) {
		'normal', 'all'
	} else { 'all', 'normal' }
    foreach ($mode in $modes) {
        $arguments = $status + @("--untracked-files=$mode")
		$trace = "$sandbox/$([guid]::NewGuid()).jsonl"
		$actual = Invoke-Program $client $arguments -ExpectedExit -1 `
			-Environment @{ GIT_TRACE2_EVENT = $trace }
		$expected[$mode] = Invoke-ReferenceGit $arguments -1
        Assert-ProgramEqual $actual $expected[$mode] "$action $mode"
        if ($expected[$mode].ExitCode -ne 0) { throw "Git status failed for $mode" }
		Assert-StatusTrace $trace -CompleteRebuild
		if ($null -ne $Traces) { $Traces[$mode] = $trace }
        $script:comparisons++
    }
	if ((Get-IndexState) -cne $initial) { throw 'Read-only status modified the index' }
	if ($PassThru) { $expected }
}

function Assert-Recovery($Before, $After) {
	# The first responses already matched Git. A gap can discard the
	# first mode while computing the second. Rewarm both.
	Write-Host "Checking recovery for $action ($($After.lastGap))"
	$null = Wait-ReadRebuild $After
	$hotPair = Get-HotReadStats { Assert-Status; Get-Stats }
	if (!$After.lastGap -or $hotPair.pid -ne $Before.pid -or
		$hotPair.baselineStarts -le $Before.baselineStarts -or
		$hotPair.directoryMisses -le $Before.directoryMisses -or
		$hotPair.directoryPublishes -le $Before.directoryPublishes) {
		throw "No directory rebuild after $($After.lastGap)"
	}
}

function Assert-Edit(
	[string]$Name, [scriptblock]$Edit, [switch]$MayRebuild,
	[switch]$Concurrent, [switch]$Directory, [switch]$RuleChange
) {
	$script:action = $Name
	# Include any work the daemon does before the first status request.
	$before = Get-Stats
	& $Edit
	$normal = $incrementalChecks % 2 -eq 1
	$traces = @{}
	$expected = Assert-Status -NormalFirst:$normal -PassThru:$Concurrent -Traces $traces
	$after = Get-Stats
	if ($after.pid -ne $before.pid) { throw "Lost daemon during $Name" }
	if ($after.overflows -gt $before.overflows) {
		Assert-Recovery $before $after
	} elseif (!$before.watching -or !$after.watching) {
		throw "Lost the active watch during $Name"
	} elseif (!$MayRebuild) {
		$delta = $after.directoryRefreshes - $before.directoryRefreshes
		$misses = $after.directoryMisses - $before.directoryMisses
		if ($after.baselineStarts -ne $before.baselineStarts -or
			($before.journal -and $before.cleanEntries -and
				$after.trackedHits -ne $before.trackedHits + 2) -or
			$after.directoryHits + $misses -ne $before.directoryHits + 2 -or
			(!$RuleChange -and $misses) -or
			($RuleChange -and $delta + $misses -ne 2) -or
			($Directory -and ($delta -ne 2 -or
				(Get-FastGitTraceValue $traces.all 'directory/reused') -lt 1))) {
			$stats = @($before, $after) | ConvertTo-Json -Compress
			throw "Unexpected cache invalidation for $Name. $stats"
		}
		$script:incrementalChecks++
		if ($Concurrent) {
			Write-Host "$Name had no gap. Directory refreshes=$delta"
		}
	}
	if ($Concurrent) {
		# The edit has already been checked before the reference read.
		# Consume any delayed Modified for the newly enumerated Burst
		# directory in both views before measuring concurrent hot reads.
		Assert-Status
		Assert-ParallelStatus $expected
	}
}

function Test-WorktreeEdits {
	$prior = $incrementalChecks
	# stats does not drain the watch. A new batch before any read
	# demonstrates that a quiet service actually woke to collect it.
	$idle = Get-Stats
	$initial = Get-IndexState
	[IO.File]::WriteAllText("$repo/a", 'awake')
	$timer = [Diagnostics.Stopwatch]::StartNew()
	do {
		Start-Sleep -Milliseconds 30
		$collected = Get-Stats
	} while ($collected.backgroundBatches -eq $idle.backgroundBatches -and
		$timer.ElapsedMilliseconds -lt 3000)
	if ($collected.backgroundBatches -le $idle.backgroundBatches -or
		$collected.hits -ne $idle.hits -or $collected.misses -ne $idle.misses -or
		$collected.trackedPublishes -ne $idle.trackedPublishes -or
		$collected.directoryPublishes -ne $idle.directoryPublishes -or
		(Get-IndexState) -cne $initial) {
		throw 'Expected passive collection without cache requests or index writes'
	}
	# Replace the observed contents before the first foreground read.
	[IO.File]::WriteAllText("$repo/a", 'late')
	Assert-Status
	Assert-Edit 'restore after collection' {
		[IO.File]::WriteAllText("$repo/a", 'base')
	}
	# Keep names short so hundreds of alternating writes fit the watch.
	# The amount of distinct work is two files, even beyond 512 events.
	Assert-Edit 'repeated edits to two tracked files' {
		for ($i = 0; $i -lt 264; $i++) {
			[IO.File]::AppendAllText("$repo/a", 'a')
			[IO.File]::AppendAllText("$repo/b", 'b')
		}
	}
	Assert-Edit 'restore both tracked files' {
		[IO.File]::WriteAllText("$repo/a", 'base')
		[IO.File]::WriteAllText("$repo/b", 'base')
	}

	$maps = "$repo/Content/Maps"
	$draft = "$maps/draft.bin"
	$loose = "$maps/Drafts"
	$nested = "$loose/Scenes"
	$rules = "$nested/.gitignore"
	Assert-Edit 'loose file beside tracked map' {
		[IO.File]::WriteAllText($draft, 'draft')
	} -Directory
	Assert-Edit 'compact loose siblings to a tracked directory' {
		foreach ($n in 1..140) {
			[IO.File]::WriteAllText("$maps/$n.new", 'new')
		}
	} -Directory
	Assert-Edit 'delete siblings without dropping unrelated files' {
		foreach ($n in 1..140) { [IO.File]::Delete("$maps/$n.new") }
	} -Directory
	Assert-Edit 'loose subtree beside tracked map' {
		[void][IO.Directory]::CreateDirectory($nested)
		[IO.File]::WriteAllText("$nested/a.bin", 'a')
		[IO.File]::WriteAllText("$nested/b.bin", 'b')
	}
	Assert-Edit 'nested ignore with one exception' {
		[IO.File]::WriteAllText($rules, "*`n!a.bin`n")
		[IO.File]::SetLastWriteTimeUtc($rules, $baseTime)
	} -RuleChange
	Assert-Edit 'replace same-size ignore at the same timestamp' {
		$tmp = "$nested/save.tmp"
		[IO.File]::WriteAllText($tmp, "*`n!b.bin`n")
		[IO.File]::SetLastWriteTimeUtc($tmp, $baseTime)
		[IO.File]::Move($tmp, $rules, $true)
	} -RuleChange
	# Even the directory record in normal mode must disappear.
	Assert-Edit 'hide entire untracked subtree' {
		[IO.File]::WriteAllText($rules, "*`n")
	} -RuleChange
	Assert-Edit 'remove nested ignore' { [IO.File]::Delete($rules) } -RuleChange

	# Relist both siblings when their parent's ignore rules change.
	$parent = "$maps/.gitignore"
	Assert-Edit 'ignore both loose siblings' {
		[IO.File]::WriteAllText($parent, "/draft.bin`n/Drafts/`n")
	} -RuleChange
	Assert-Edit 'remove ancestor rules' {
		[IO.File]::Delete($parent)
	} -RuleChange
	$moved = "$repo/Content/Moved"
	Assert-Edit 'move tracked subtree with loose children' {
		[IO.Directory]::Move($maps, $moved)
	} -MayRebuild
	Assert-Edit 'restore tracked subtree with loose children' {
		[IO.Directory]::Move($moved, $maps)
	} -MayRebuild
	Assert-Edit 'remove loose file after restoration' {
		[IO.File]::Delete($draft)
	}
	Assert-Edit 'remove loose subtree after restoration' {
		[IO.Directory]::Move($loose, "$sandbox/export-drafts")
	}
	$checks = $incrementalChecks - $prior
	if (!$checks) { throw 'No gap-free incremental checks' }
	Write-Host "Worktree edits passed. Incremental=$checks"
}

$sandbox = New-TestSandbox
$repo = "$sandbox/压力 test"
$index = "$repo/.git/index"
$hot = "$repo/Script/连续.as"
$mesh = "$repo/Content/mesh.uasset"
$baseTime = [DateTime]::UnixEpoch.AddYears(50)
$asset = [byte[]]::new(4096)
try {
    foreach ($dir in 'Script', 'Content/Maps', 'Content/Loose') {
        [void][IO.Directory]::CreateDirectory("$repo/$dir")
    }
	$version = Invoke-Program $client @('--version')
	$reference = Invoke-ReferenceGit @('--version')
	$utf8 = [Text.Encoding]::UTF8
	$current = $utf8.GetString($version.Stdout).Trim()
	$native = $utf8.GetString($reference.Stdout).Trim()
	$suffix = ' \(FastGit [^)]+\)$'
	if (($current -replace $suffix) -cne ($native -replace $suffix)) {
		throw "Expected matching Git versions: $current vs $native"
	}
	$null = Invoke-ReferenceGit @('init', '-q', '-b', 'main')
    foreach ($setting in 'core.autocrlf', 'core.filemode', 'core.fsmonitor', 'core.untrackedCache') {
		$null = Invoke-ReferenceGit @('config', $setting, 'false')
    }
    [IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
    [IO.File]::WriteAllText($hot, 'value-000')
    [IO.File]::SetLastWriteTimeUtc($hot, $baseTime)
    [IO.File]::WriteAllText("$repo/Script/stage.as", 'base')
    [IO.File]::WriteAllText("$repo/Script/old.as", 'move')
    [IO.File]::WriteAllBytes($mesh, $asset)
    [IO.File]::WriteAllBytes("$repo/Content/Maps/original.umap", [byte[]](0, 255, 42))
	[IO.File]::WriteAllText("$repo/a", 'base')
	[IO.File]::WriteAllText("$repo/b", 'base')
	foreach ($path in '.gitignore', 'a', 'b', 'Script/old.as', 'Content/Maps/original.umap') {
		[IO.File]::SetLastWriteTimeUtc("$repo/$path", $baseTime)
	}
	$null = Invoke-ReferenceGit @('add', '--', '.gitignore', 'Script',
		'Content', 'a', 'b')
	$null = Invoke-ReferenceGit @('-c', 'user.name=Stress', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
    [IO.File]::WriteAllBytes("$repo/Content/Loose/new.umap", $asset)
    [IO.File]::WriteAllBytes("$repo/Content/Loose/保留.uasset", $asset)

    $action = 'warm cache'
	# NTFS can report Modified for Content/Loose on first enumeration.
	# Finish fixture setup before arming the watch for the cold/hot pair.
	$null = Invoke-ReferenceGit ($status + '--untracked-files=all')
    $null = Invoke-Program $Exe @('self', 'start')
    Assert-Status
    $cold = Get-Stats
    if ($cold.overflows -gt 0) {
        # A volume journal gap between the cold queries discards mode one.
        # Establish both snapshots again before measuring the hot pair.
        Assert-Status
        $cold = Get-Stats
    }
	$traces = @{}
	Assert-Status -Traces $traces
	$warm = Get-Stats
	if ($warm.overflows -gt $cold.overflows) {
		Assert-Recovery $cold $warm
	} else {
		if ($warm.journal -and !$warm.cleanEntries) { throw 'No tracked entries certified at warmup' }
		Assert-HotReads $cold $warm $traces.Values
	}

    # 最终内容和上次检查同长且 mtime 相同, 但与 index 时间不同, Git 必须重新核对内容.
	Assert-Edit 'same-size burst' {
		for ($i = 1; $i -le 16; $i++) {
			$value = 'value-{0:d3}' -f $i
			[IO.File]::WriteAllText($hot, $value)
		}
		[IO.File]::SetLastWriteTimeUtc($hot, $baseTime.AddSeconds(1))
	}
	Assert-Edit 'truncate, grow and restore' {
		[IO.File]::WriteAllText($hot, '')
		[IO.File]::WriteAllText($hot, ('x' * 8192))
		[IO.File]::WriteAllText($hot, 'value-000')
		[IO.File]::SetLastWriteTimeUtc($hot, $baseTime.AddSeconds(1))
	}
	Test-WorktreeEdits

    # 每轮无放回抽取, 同一 seed 的短跑可复现长跑前缀.
    $actions = [string[]]@('rewrite', 'resize', 'replace', 'move', 'git mv', 'ignore', 'stage', 'restore', 'import')
    $pending = [Collections.Generic.List[string]]::new()
    while ($step -lt $Steps) {
        $step++
        if (!$pending.Count) { $pending.AddRange($actions) }
        $slot = $random.Next($pending.Count)
        $action = $pending[$slot]
        $pending.RemoveAt($slot)
        switch ($action) {
            'rewrite' {
                for ($i = 0; $i -lt 12; $i++) {
                    [IO.File]::WriteAllText($hot, ('value-{0:d3}' -f $random.Next(1, 1000)))
                }
            }
            'resize' {
                [IO.File]::WriteAllText($hot, ('x' * $random.Next(100, 65536)))
                Assert-Status
                [IO.File]::WriteAllText($hot, 'value-000')
            }
            'replace' {
                $random.NextBytes($asset)
                [IO.File]::WriteAllBytes("$repo/Content/save.tmp", $asset)
                [IO.File]::Move("$repo/Content/save.tmp", $mesh, $true)
            }
            'move' {
                $from, $to = "$repo/Script/old.as", "$repo/Script/新 文件.as"
                if ([IO.File]::Exists($to)) { $from, $to = $to, $from }
                [IO.File]::Move($from, $to)
            }
            'git mv' {
                $from, $to = 'Content/Maps/original.umap', 'Content/Maps/新 地图.umap'
                if ([IO.File]::Exists("$repo/$to")) { $from, $to = $to, $from }
				$null = Invoke-ReferenceGit @('mv', '--',
					$from, $to)
            }
            'ignore' {
                $ignore = "$repo/Content/.gitignore"
                if ([IO.File]::Exists($ignore)) { [IO.File]::Delete($ignore) }
                else { [IO.File]::WriteAllText($ignore, "Loose/*`n!Loose/保留.uasset`n") }
            }
            'stage' {
                [IO.File]::WriteAllText("$repo/Script/stage.as", "staged-$step")
				$null = Invoke-ReferenceGit @('add', '--',
					'Script/stage.as')
                [IO.File]::WriteAllText("$repo/Script/stage.as", "unstaged-$step")
                Assert-Status
				$null = Invoke-ReferenceGit @('restore',
					'--staged', '--', 'Script/stage.as')
            }
            'restore' {
                [IO.File]::WriteAllText("$repo/Script/stage.as", "discard-$step")
                Assert-Status
				$null = Invoke-ReferenceGit @('restore',
					'--worktree', '--', 'Script/stage.as')
            }
            'import' {
                $batch = "$repo/Content/Imported"
                if ([IO.Directory]::Exists($batch)) {
                    [IO.Directory]::Move($batch, "$sandbox/export-$step")
                } else {
                    [void][IO.Directory]::CreateDirectory("$sandbox/import/nested")
                    [IO.File]::WriteAllBytes("$sandbox/import/nested/场景.umap", $asset)
                    [IO.File]::WriteAllBytes("$sandbox/import/hidden.tmp", $asset)
                    [IO.Directory]::Move("$sandbox/import", $batch)
                }
            }
        }
        Assert-Status
    }

	# A gap during the last random step could leave only one mode warm.
	Assert-Status
	# The names exceed one watch buffer, but a background reader could
	# drain them without losing events. Always check both full responses.
	$burst = "$repo/Content/Burst"
	Assert-Edit 'large burst and concurrent clients' {
		[void][IO.Directory]::CreateDirectory($burst)
		$padding = 'b' * 72
		for ($i = 0; $i -lt 1536; $i++) {
			$path = "$burst/$padding-$i.uasset"
			[IO.File]::WriteAllText($path, '')
		}
		[IO.File]::WriteAllText($hot, 'after burst')
	} -Concurrent
	Assert-Edit 'watch after large burst' {
		[IO.Directory]::Move($burst, "$sandbox/burst")
	}
	$after = Get-Stats
    $action = 'restart'
    $null = Invoke-Program $Exe @('self', 'restart')
    Assert-Status
	$cold = Get-Stats
	$traces = @{}
	Assert-Status -Traces $traces
    $restarted = Get-Stats
    if (!$restarted.running -or $restarted.pid -eq $after.pid) {
        throw 'Restart did not produce a new daemon with working cache'
    }
	if ($restarted.overflows -gt $cold.overflows) {
		Assert-Recovery $cold $restarted
	} else {
		Assert-HotReads $cold $restarted $traces.Values
	}
	Write-Host "Stress passed. Seed=$Seed steps=$Steps comparisons=$comparisons tracked=$($after.trackedHits) directory=$($after.directoryHits) refreshes=$($after.directoryRefreshes) gaps=$($after.overflows)"
} catch {
    throw "Stress failed. Seed=$Seed steps=$Steps step=$step action=$action. $($_.Exception.Message)"
} finally {
    Remove-TestSandbox @($repo)
}
