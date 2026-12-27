#requires -Version 7.2
# 调用方使用独立的 $sandbox, $repo 和 $Exe.
function New-TestSandbox {
    $path = Join-Path ([IO.Path]::GetTempPath()) "FastGit-test-$([guid]::NewGuid())"
    [void][IO.Directory]::CreateDirectory($path)
    [IO.File]::WriteAllText("$path/empty.config", '')
    $path
}

function Invoke-Program {
    param(
        [string]$Program, [string[]]$Arguments, [string]$Directory = $repo,
        [hashtable]$Environment = @{}, [byte[]]$StdinBytes = @(), [int]$ExpectedExit = 0,
        [scriptblock]$OnStarted, [int]$TimeoutMs = 30000
    )
    $start = [Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }

    # 仅修改子进程的环境. 防止外部 GIT_DIR, GIT_INDEX_FILE 或 hooks 影响隔离仓库.
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(FAST)?GIT_') { [void]$start.Environment.Remove($key) }
    }
    $start.Environment['HOME'] = $sandbox
    $start.Environment['LOCALAPPDATA'] = $sandbox
    $start.Environment['XDG_CONFIG_HOME'] = $sandbox
    $start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
    $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $start.Environment['LC_ALL'] = 'C'
    foreach ($pair in $Environment.GetEnumerator()) { $start.Environment[$pair.Key] = $pair.Value }
    if ($start.Environment['GIT_TRACE2_EVENT'] -and !$start.Environment['GIT_TRACE2_EVENT_NESTING']) {
        $start.Environment['GIT_TRACE2_EVENT_NESTING'] = '16'
    }

    # 同时读取两个原始字节流. PowerShell 的文本管道会改写换行和二进制输出.
    $stdout = [IO.MemoryStream]::new()
    $stderr = [IO.MemoryStream]::new()
    $p = [Diagnostics.Process]::Start($start)
    try {
        $outTask = $p.StandardOutput.BaseStream.CopyToAsync($stdout)
        $errTask = $p.StandardError.BaseStream.CopyToAsync($stderr)
        if ($StdinBytes.Length) { $p.StandardInput.BaseStream.Write($StdinBytes, 0, $StdinBytes.Length) }
        $p.StandardInput.Close()
        if ($OnStarted) {
            try { $null = & $OnStarted $p }
            catch {
                if (!$p.HasExited) {
                    $p.Kill($true)
                    [void]$p.WaitForExit(5000)
                }
                throw
            }
        }
        if (!$p.WaitForExit($TimeoutMs)) {
            $p.Kill($true)
            throw "Timeout running $Program $Arguments"
        }
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($outTask, $errTask), 5000)) {
            throw "Output stream still open after $Program $Arguments exited"
        }
        if ($ExpectedExit -ge 0 -and $p.ExitCode -ne $ExpectedExit) {
            throw "$Program $Arguments exited $($p.ExitCode) in $Directory. $([Text.Encoding]::UTF8.GetString($stderr.ToArray()))"
        }
        [pscustomobject]@{ ExitCode = $p.ExitCode; Stdout = $stdout.ToArray(); Stderr = $stderr.ToArray() }
    } finally {
        $p.Dispose()
        $stdout.Dispose()
        $stderr.Dispose()
    }
}

function Initialize-ListingGate {
    if ('ListingGate' -as [type]) { return }
    # A level-one oplock holds Git's first read of the root ignore file
    # until the edit is complete. No timing assumptions about the walk.
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class ListingGate
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, int flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle file, int code,
        IntPtr input, int inputSize, IntPtr output, int outputSize,
        IntPtr returned, ref NativeOverlapped operation);

    public static void Run(string path, Action<WaitHandle, IDisposable> read)
    {
        using var ready = new ManualResetEvent(false);
        // Keep this event-only OVERLAPPED out of the managed I/O completion port.
        using var file = CreateFileW(path, 0x80000000, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x40000000, IntPtr.Zero);
        if (file.IsInvalid) throw new System.ComponentModel.Win32Exception();
        var request = GC.AllocateArray<NativeOverlapped>(1, pinned: true);
        request[0].EventHandle = ready.SafeWaitHandle.DangerousGetHandle();
        const int requestLevel1 = 0x90000, pending = 997;
        if (DeviceIoControl(file, requestLevel1, IntPtr.Zero, 0, IntPtr.Zero, 0,
                IntPtr.Zero, ref request[0]) || Marshal.GetLastWin32Error() != pending)
            throw new System.ComponentModel.Win32Exception();
        try { read(ready, file); }
        finally
        {
            file.Dispose();
            ready.WaitOne(); // Closing the handle also completes a pending request.
            GC.KeepAlive(request);
        }
    }
}
'@
}

function Assert-ListingIndex([string]$Step) {
	if ([IO.File]::Exists("$index.lock") -or [IO.File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
		throw "$Step changed or locked the index"
	}
}

# Callers provide $client, $Git, $repo, $trace and the index baseline.
# When a reader is held at the first root rule, check the in-progress
# Trace2 stream before editing. No wall-clock delay controls the race.
function Invoke-CheckedListing {
	param(
		[string[]]$Command, [string]$Step, [scriptblock]$Edit,
		[ValidateSet('both', 'local', 'raw')][string]$Source = 'both'
	)
	[IO.File]::WriteAllText($trace, '')
	$options = @{ GIT_TEST_FSCACHE = '1'; GIT_TRACE2_EVENT = $trace }
	if ($Edit) {
		Initialize-ListingGate
		$result = @{}
		[ListingGate]::Run("$repo/.gitignore", {
			param($reading, $lease)
			$result.actual = Invoke-Program $client $Command -Environment $options -ExpectedExit -1 -OnStarted {
				try {
					if (!$reading.WaitOne(5000)) { throw "No root rule read for $Step" }
					$reader = [IO.StreamReader]::new([IO.File]::Open($trace, 'Open', 'Read', 'ReadWrite,Delete'))
					try { $started = $reader.ReadToEnd() } finally { $reader.Dispose() }
					if (($Source -ne 'raw' -and !$started.Contains('directory/prefetched')) -or
						($Source -ne 'local' -and !$started.Contains('directory/listings_available')) -or
						$started.Contains('directory/listings_reused')) {
						$seen = foreach ($key in 'directory/prefetched', 'directory/listings_available',
							'directory/listings_reused', 'rebuild_bypass', 'rebuild_transition') {
							"$key=$([int]$started.Contains($key))"
						}
						throw "$Step did not prepare $Source listings before the root rule read. Events seen $($seen -join ' ')"
					}
					& $Edit
				} finally { $lease.Dispose() }
			}
		})
		$actual = $result.actual
	} else {
		$actual = Invoke-Program $client $Command -Environment $options -ExpectedExit -1
	}
	Assert-ListingIndex "FastGit $Step"
	$expected = Invoke-Program $Git $Command -Environment @{ GIT_TEST_FSCACHE = '1' }
	Assert-ListingIndex "Git $Step"
	Assert-ProgramEqual $actual $expected $Step
	[Text.Encoding]::UTF8.GetString($expected.Stdout).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
}

function Wait-IndexClient([Diagnostics.Process]$Waiter, [switch]$Observed) {
	$name = "Local\FastGit.index-wait.$($Waiter.Id)"
	$signal = $null
	$timer = [Diagnostics.Stopwatch]::StartNew()
	while (![Threading.EventWaitHandle]::TryOpenExisting(
		$name, [ref]$signal)) {
		if ($Waiter.WaitForExit(10) -or
			$timer.ElapsedMilliseconds -gt 5000) {
			throw "No waiting client for PID $($Waiter.Id)"
		}
	}
	try {
		# An open writer prevents sampling. Only a closed lock can
		# signal the event after the client records possible owners.
		if ($Observed -and !$signal.WaitOne(5000)) {
			throw 'Waiter did not observe the stale lock'
		}
	} finally {
		$signal.Dispose()
	}
}

function Assert-ProgramEqual($actual, $expected, [string]$Context) {
    foreach ($stream in 'Stdout', 'Stderr') {
        if ([Convert]::ToBase64String($actual.$stream) -cne [Convert]::ToBase64String($expected.$stream)) {
            $want = [Text.Encoding]::UTF8.GetString($expected.$stream).Replace("`0", '<NUL>')
            $got = [Text.Encoding]::UTF8.GetString($actual.$stream).Replace("`0", '<NUL>')
            throw "$stream differs for $Context. Git [$want] FastGit [$got]"
        }
    }
    if ($actual.ExitCode -ne $expected.ExitCode) {
        throw "Exit code differs for $Context. Git $($expected.ExitCode) FastGit $($actual.ExitCode)"
    }
}

# Compare only the top-level process. Submodules can run their own Git.
function Get-FastGitTraceValue([string]$Path, [string]$Key) {
    $sid = $null
    $value = $null
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if (!$sid) {
            $sid = ($line | ConvertFrom-Json).sid
        }
        if (!$line.Contains('"fastgit"') -or !$line.Contains($Key)) { continue }
        $event = $line | ConvertFrom-Json
        if ($event.sid -ceq $sid -and $event.event -ceq 'data' -and
            $event.category -ceq 'fastgit' -and $event.key -ceq $Key) {
            $value = [long]$event.value
        }
    }
    $value
}

# Only a successful refresh during the triggering preload can supply a
# hit. Its own checkpoints and final frame can cover the same records.
function Assert-RebuildTrace([string]$Path, [int]$LiteralCount = 0, [switch]$PassThru) {
    $sid = $null
    $count = 0
    $unexpected = $null
    $tracked = @{}
    $refreshes = $refreshed = 0
    $pending = $entries = $batches = $ready = 0L
    $listings = @{}
    $pages = $attempted = $prefetched = 0L
    $recheck = @{}
    $literals = @{}
    $budgetKeys = 'scan/requested_workers', 'scan/granted_workers', 'scan/contention'
    $budget = @()
    $candidates = $null
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if (!$sid) { $sid = ($line | ConvertFrom-Json).sid }
        if (!$line.Contains('"fastgit"')) { continue }
        $event = $line | ConvertFrom-Json
        if ($event.sid -cne $sid -or $event.event -cne 'data' -or $event.category -cne 'fastgit') { continue }
        if ($pending) {
            if ($event.key -cne 'tracked/checkpoint_ready' -or [long]$event.value -notin 0, 1) {
                throw "Missing checkpoint result in $Path. $line"
            }
            $entries += $pending
            $batches++
            $ready += [long]$event.value
            $pending = 0L
            continue
        }
        # The tracked scan and a private directory prefetch can each
        # request workers. Older builds emit no budget records.
        if (!$budget.Count -and $event.key -ceq 'scan/rebuild_yield' -and [long]$event.value -eq 1) { continue }
        if ($budget.Count -or $event.key -clike 'scan/*') {
            if ($event.key -cne $budgetKeys[$budget.Count]) { throw "Unexpected scan field in $Path. $line" }
            $budget += [long]$event.value
            if ($budget.Count -eq 3) {
                $requested, $granted, $limited = $budget
                if ($requested -lt 2 -or $granted -lt 1 -or $granted -gt $requested -or
                    $limited -ne [int]($granted -lt $requested)) {
                    throw "Invalid scan budget in $Path. Requested $requested, granted $granted, contention $limited"
                }
                $budget = @()
            }
            continue
        }
        if ($event.key -ceq 'directory/prefetch_candidates') { $candidates = [long]$event.value }
        if (($event.key -ceq 'directory/prefetch_previous_permille' -and [long]$event.value -gt 1000) -or
            ($event.key -ceq 'directory/prefetch_planned' -and
                ([long]$event.value -lt 512 -or [long]$event.value -gt $candidates))) {
            throw "Invalid directory prefetch plan in $Path. $line"
        }
        # A listings ticket can lend raw pages, never an exact directory
        # result. A page may be opened for a check and again for a walk.
        if ($event.key -ceq 'directory/prefetch_attempted') { $attempted += [long]$event.value }
        if ($event.key -ceq 'directory/prefetched') { $prefetched += [long]$event.value }
        if ($event.key -ceq 'directory/listings_checkpoint') {
            if (!$listings['listings_ticket'] -or !$candidates -or [long]$event.value -lt 0) {
                throw "Unexpected listing checkpoint in $Path. $line"
            }
            $pages += [long]$event.value
            continue
        }
        if ($event.key -ceq 'directory/dirty_bytes') {
            if ($listings.Count -or [long]$event.value -lt 1 -or [long]$event.value -gt 16MB) {
                throw "Invalid listing changes in $Path. $line"
            }
            $listings['dirty_bytes'] = [long]$event.value
            continue
        }
        # Each source frame can report clean descendants before the
        # receiver counts the distinct pages available for this walk.
        if ($event.key -ceq 'directory/listings_clean_descendants' -and $listings['listings_ticket'] -and
            !$listings.ContainsKey('listings_available') -and [long]$event.value -gt 0) { continue }
        if ($event.key -cmatch '^directory/(reused|checks|listings_(ticket|available|reused|scopes|changed|scoped_used))$' -or
            $event.key -cmatch '^directory/(listings_(covered|expired|invalidated|subscopes|rechecked|child_probes|prefetch_retry))$') {
            $key = $Matches[1]
            $value = [long]$event.value
            if ($listings.ContainsKey($key) -or $value -lt 0 -or
                ($key -ceq 'listings_ticket' -and $value -ne 1) -or
                ($key -cne 'listings_ticket' -and !$listings['listings_ticket']) -or
                ($key -cin 'reused', 'checks' -and $value -ne 0)) {
                throw "Invalid directory borrowing in $Path. $line"
            }
            $listings[$key] = $value
            continue
        }
        # ReFS can also prove a tracked lookup from private prefetch.
        if ($event.key -ceq 'directory/tracked_lookups_reused' -and [long]$event.value -gt 0 -and
            ($attempted -or $listings['listings_available'])) { continue }
        # Watch setup may fail before the service issues a ticket.
        if (($event.key -ceq 'directory/fallback' -and $event.value -eq 10) -or
            (($event.key -cmatch '^directory/(hooks_us|prepare_us|prefetched|prefetch_[a-z_]+)$' -or
              $event.key -cmatch '^directory/listings_(watch_us|watch_error|scope_failures|scope_error)$' -or
              $event.key -cmatch '^directory/(reused_directory_lookups|inline_leaves)$' -or
              $event.key -cmatch '^directory/reopen_(root|walk|times|names|open_us|rules_us)$') -and
             [long]$event.value -ge 0)) { continue }
        # A serial literal diff builds the bitmap and consumes it in diff-files.
        if ($LiteralCount -gt 0 -and $event.key -cin 'pathspec/literals', 'pathspec/diff_literals') {
            if ([string]$event.value -cne [string]$LiteralCount -or $literals.ContainsKey($event.key)) {
                throw "Invalid literal pathspec count in $Path. Expected $LiteralCount once. $line"
            }
            $literals[$event.key] = $true
            continue
        }
        if ($event.key -cmatch '^tracked/recheck_(paths|lstat)$') {
            if ([long]$event.value -lt 0 -or $recheck.ContainsKey($Matches[1])) {
                throw "Invalid gap recheck in $Path. $line"
            }
            $recheck[$Matches[1]] = [long]$event.value
            continue
        }
        if ($event.key -cin 'tracked/checkpoint_entries', 'tracked/refresh') {
            $value = [long]$event.value
            if (!$tracked['workers'] -or $tracked.ContainsKey('armed')) {
                throw "Unexpected preload progress in $Path. $line"
            }
            if ($event.key -ceq 'tracked/checkpoint_entries') {
                if ($value -lt 1 -or $value -gt 131072) { throw "Invalid checkpoint in $Path. $line" }
                $pending = $value
            } else {
                $refreshes++
                if ($value -notin 0, 1 -or $refreshes -gt 8) { throw "Invalid refresh in $Path. $line" }
                $refreshed += $value
            }
            continue
        }
        if ($event.key -cmatch '^tracked/(workers|armed|late_hits|by_parent|by_name|fscache|hits|checked|handoff|handoff_listings|handoff_listing_bytes|git_us|fastgit_client_us)$') {
            if ([long]$event.value -lt 0 -or $tracked.ContainsKey($Matches[1])) {
                throw "Invalid foreground check in $Path. $line"
            }
            $tracked[$Matches[1]] = [long]$event.value
            continue
        }
        if ($event.key -cne 'rebuild_bypass' -or $event.value -ne 1) {
            $unexpected ??= $line
            continue
        }
        $count++
    }
    if ($budget.Count) { throw "Incomplete scan budget in $Path. $budget" }
    if ($pending) { throw "Incomplete checkpoint in $Path" }
    if ($listings.Count -and (!$listings['listings_ticket'] -or
        !$listings.ContainsKey('reused') -or !$listings.ContainsKey('checks') -or
        !$listings.ContainsKey('listings_reused') -or ($listings.listings_reused -and !$listings['listings_available']) -or
        $pages -gt $prefetched -or $prefetched -gt $attempted)) {
        throw "Invalid listing transfer in $Path. $pages shared, $prefetched read, $attempted attempted. $($listings | ConvertTo-Json -Compress)"
    }
    if ($unexpected) { throw "Unexpected FastGit data during native fallback in $Path. $unexpected" }
    if ($count -ne 1) { throw "Expected one rebuild bypass in $Path, got $count" }
    if ($LiteralCount -gt 0 -and $literals.Count -ne 2) {
        throw "Incomplete serial literal pathspec trace in $Path"
    }
    if ($recheck.Count -and ($recheck.Count -ne 2 -or $recheck.paths -le 0)) {
        throw "Incomplete gap recheck in $Path"
    }
    if ($tracked.ContainsKey('handoff_listings') -or $tracked.ContainsKey('handoff_listing_bytes')) {
        if (!$tracked.ContainsKey('fscache') -or !$tracked.ContainsKey('handoff_listings') -or
            !$tracked.ContainsKey('handoff_listing_bytes') -or $tracked.handoff_listings -gt $tracked.checked -or
            [bool]$tracked.handoff_listings -ne [bool]$tracked.handoff_listing_bytes -or
            $tracked.handoff_listing_bytes + 20L * $tracked.handoff -gt 64MB) {
            throw "Invalid directory handoff in $Path. $($tracked | ConvertTo-Json -Compress)"
        }
    }
    if ($tracked.Count -and ($tracked['armed'] -notin 0, 1 -or
        $tracked.ContainsKey('late_hits') -ne [bool]$refreshes -or
        $tracked['hits'] -ne [long]$tracked['late_hits'] -or (!$refreshed -and $tracked.hits) -or
        !$tracked.ContainsKey('checked') -or $entries -gt $tracked.checked -or
        !$tracked.ContainsKey('handoff') -or $tracked.handoff -gt $tracked.checked -or
        $tracked.handoff -gt 64MB / 20 -or
        ($tracked.ContainsKey('fscache') -and $tracked.fscache -ne $tracked.checked) -or
        [long]$tracked['by_name'] + [long]$tracked['by_parent'] -gt $tracked.checked)) {
        throw "Invalid tracked handoff in $Path. $($tracked | ConvertTo-Json -Compress)"
    }
    if ($PassThru) {
        [pscustomobject]@{
            Sid = $sid; Handoff = [long]$tracked['handoff']; Entries = $entries; Batches = $batches; Ready = $ready
        }
    }
}

function Assert-InitialRebuild($Stats, [string]$Trace) {
    if (!$Stats.running -or !$Stats.watching -or $Stats.rebuilding -or $Stats.rebuildPid -or
        $Stats.rebuildsFailed -or ($Stats.journal -and ($Stats.rebuildsStarted -ne 1 -or
            $Stats.rebuildsCompleted -ne 1 -or $Stats.rebuildBypasses -ne 1 -or
            $null -eq $Stats.lastRebuildMs -or $Stats.lastRebuildMs -lt 0))) {
        throw "Unexpected first rebuild. $($Stats | ConvertTo-Json -Compress)"
    }
    if ($Stats.journal -and $Trace) { Assert-RebuildTrace $Trace }
}

# Read only after stopping the original daemon so all queued events are on disk.
function Assert-RebuildPreload($Stats, [string]$Trace, [int]$Entries, [switch]$TrackedOnly) {
    $progress = Assert-RebuildTrace $Trace -PassThru
    if ($progress.Sid -notmatch '-P([0-9a-f]{8})$') { throw "Missing Git PID in $Trace" }
    $foreground = [Convert]::ToInt32($Matches[1], 16)
    $staged = $progress.Handoff
    # These fixtures fit a single handoff. A successful final frame
    # covers all earlier checkpoints, not just the newly added entries.
    $offered = if ($staged) { $staged } else { $progress.Entries }
    $result = Invoke-Program $Exe @('self', 'logs', '--json') $Stats.root
    $events = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
    $fills = @($events | Where-Object {
        $_.kind -eq 'cache' -and ($_.reason -eq 'cold fill' -or
            ($_.reason -eq 'partial fill' -and $_.command -eq 'tracked' -and
             $_.PSObject.Properties['workerPid'])) -and
        $_.pid -eq $Stats.pid -and $_.generation -eq $Stats.generation -and
        (!$TrackedOnly -or $_.command -eq 'tracked')
    })
    $expected = if ($TrackedOnly) { 1 } else { 2 }
    if ($fills.Count -ne $expected -or $fills[0].command -ne 'tracked' -or
        $fills[0].clientPid -le 0 -or $fills[0].clientPid -in $foreground, $Stats.pid -or
        $fills[0].trackedHits + $fills[0].trackedChecked -ne $Entries -or
        $fills[0].trackedHits -gt $offered) {
        throw "Expected one background preload covering $Entries entries. $($fills | ConvertTo-Json -Compress)"
    }
    $partial = $fills[0].reason -eq 'partial fill'
    if ($staged -or $progress.Batches) {
        $job = @($events | Where-Object {
            $_.kind -eq 'rebuild' -and $_.pid -eq $Stats.pid -and
            $_.rebuildId -eq $fills[0].rebuildId -and $_.reason -eq 'completed'
        })
        # Checkpoints may have been consumed before the owner closed its
        # gate. The service counts only net additions from each source.
        if ($job.Count -ne 1 -or $job[0].triggerPid -ne $foreground -or
            $job[0].workerPid -ne $fills[0].clientPid -or $job[0].handoffEntries -gt $staged -or
            $job[0].foregroundOffers -gt $progress.Batches -or $job[0].foregroundBatches -lt $progress.Ready -or
            $job[0].foregroundBatches -gt $job[0].foregroundOffers -or
            $job[0].foregroundVerified -lt $progress.Ready -or $job[0].foregroundVerified -gt $progress.Entries -or
            $job[0].handoffEntries + $job[0].foregroundVerified -gt $offered -or
            $job[0].handoffEntries + $job[0].foregroundVerified -lt $fills[0].trackedHits) {
            throw "Foreground, service and worker disagree on the handoff. $($job | ConvertTo-Json -Compress)"
        }
    }
    if ($fills[0].trackedMode -ne 'fscache' -or ($partial -and !$offered) -or
        (!$partial -and $fills[0].trackedHits)) {
        throw "Unexpected worker preload after staging $staged entries. $($fills[0] | ConvertTo-Json -Compress)"
    }
    if (!$TrackedOnly -and ($fills[1].command -ne 'directory' -or
        $fills[0].clientPid -ne $fills[1].clientPid -or
        !$fills[1].preloaded -or $fills[1].PSObject.Properties['prefetched'])) {
        throw "Expected one shared FSCache preload for $Entries entries. $($fills | ConvertTo-Json -Compress)"
    }
    foreach ($row in $fills) {
        # A shared directory walk may spend less than 0.005 ms outside
        # Git. Its client component then rounds to 0 in the JSON log.
        if ($row.indexEntries -ne $Entries -or !$row.journal -or $row.pathspecItems -ne 0 -or
            $row.fastGitClientMs -lt 0 -or ($Entries -ge 1000 -and ($row.gitMs -le 0 -or
                ($row.command -eq 'tracked' -and $row.trackedChecked -and $row.fastGitClientMs -eq 0)))) {
            throw "Unexpected traversal or client timing on a shared preload. $row"
        }
    }
}

function Test-JournalFallback($Before, $After) {
    $Before.running -and $After.running -and $Before.pid -eq $After.pid -and
        $Before.journal -and !$After.journal -and $After.watching -and
        $After.overflows -gt $Before.overflows
}

# Allow one observed, verified loss of the USN baseline. A new watch
# can have a journal even when the previous parent could not be opened.
function Test-ReadReset($Before, $After, [switch]$DeferredDelete) {
    $Before.running -and $Before.journal -and $After.running -and
        $Before.pid -eq $After.pid -and
        $After.overflows -eq $Before.overflows + 1 -and
        $After.lastGap -eq $After.lastInvalidation -and
        ($After.lastGap -in 'USN parent open failed: 87', 'USN parent open failed: 5',
            'USN parent limit', 'USN time limit' -or
         ($DeferredDelete -and $After.lastGap -eq 'USN missing parent' -and
            $After.lastGapDetail -in 'delete history mismatch',
                'delete history directory rename', 'delete history parent changed',
                'delete history empty unlink'))
}

# Call only after confirming output and index invariants. The exception
# permits a single full retry of a read trial, never a Git writer.
function Assert-ReadContinuity($Before, $After, [string]$Context,
    [switch]$IndexOnly, [switch]$Others, [switch]$DeferredDelete) {
    if (!(Test-ReadReset $Before $After -DeferredDelete:$DeferredDelete)) { return }
    if ($After.watching -and $After.baselineStarts -ne $Before.baselineStarts + 1 -or
        $After.watching -and $IndexOnly -and $After.indexMisses -le $Before.indexMisses -or
        $After.watching -and $Others -and $After.directoryMisses -le $Before.directoryMisses) {
        throw "$Context did not establish a new baseline after $($After.lastGap)"
    }
    $gap = [InvalidOperationException]::new(
        "$Context lost its watch after $($After.lastGap)")
    $gap.Data['FastGitReadGap'] = $true
    $gap.Data['FastGitPid'] = $After.pid
    throw $gap
}

# Repeat the complete read sequence once, retaining the same daemon.
# The caller restores only its test files. Never wrap a Git writer.
function Invoke-MonitoredTrial([scriptblock]$Trial) {
	try { & $Trial $false }
	catch [InvalidOperationException] {
		if (!$_.Exception.Data['FastGitReadGap']) { throw }
		$original = $_.Exception.Data['FastGitPid']
		Write-Host "$($_.Exception.Message). Rechecking the entire case."
		& $Trial $true
		if ((Get-Stats).pid -ne $original) {
			throw 'Daemon changed during the recovery check'
		}
	}
}

# A passive sample may see the worker queued or running. Finish just that
# rebuild before comparing the next planned read against the cold counters.
function Wait-ReadRebuild($Stats) {
    if (!$Stats.PSObject.Properties['rebuilding'] -or !$Stats.rebuilding) { return $Stats }
    $done = Get-Stats $Stats.root $Stats.git -Wait
    if (!$done.running -or $done.root -ne $Stats.root -or $done.pid -ne $Stats.pid -or
        $done.startedAt -ne $Stats.startedAt -or $done.rebuildsStarted -ne $Stats.rebuildsStarted -or
        $done.rebuildsCompleted -ne $Stats.rebuildsCompleted + 1 -or
        $done.rebuildsFailed -ne $Stats.rebuildsFailed) {
        throw "Expected the same daemon to finish one rebuild. $(@($Stats, $done) | ConvertTo-Json -Compress)"
    }
    $done
}

# Check reuse of actual data. A status can hit the directory cache with
# no certifiable tracked entries, or on a volume with no usable journal.
function Get-HotReadStats([scriptblock]$Sample) {
    $cold = & $Sample
    if (!$cold.running) { throw "No daemon after $Sample" }
    $cold = Wait-ReadRebuild $cold
    $hot = & $Sample
    if ((Test-ReadReset $cold $hot -DeferredDelete) -or (Test-JournalFallback $cold $hot)) {
        Write-Host "Checking reuse after $($hot.lastGap)"
        $cold = Wait-ReadRebuild $hot
        $hot = & $Sample
    }
    if (!$hot.running -or !$hot.watching -or $hot.pid -ne $cold.pid -or
        $hot.hits -le $cold.hits -or $hot.overflows -ne $cold.overflows -or
        ($hot.PSObject.Properties['directoryMisses'] -and
            ($hot.directoryMisses -ne $cold.directoryMisses -or
             $hot.indexMisses -ne $cold.indexMisses -or
             $cold.cleanEntries -gt 0 -and $hot.trackedMisses -ne $cold.trackedMisses))) {
        $stats = @($cold, $hot) | ConvertTo-Json -Compress
        throw "No cache hit for $Sample. $stats"
    }
    $hot
}

function Assert-StatusAfterListing($Prior, [scriptblock]$ReadStatus) {
    $listed = Get-Stats
    if (!$Prior.running -or !$listed.running -or !$listed.watching -or
        $listed.pid -ne $Prior.pid) {
        throw 'Expected the listing to use the same monitored worktree'
    }
    if ($listed.baselineStarts -eq $Prior.baselineStarts) { return }
    $expired = !$Prior.journal -and $listed.lastInvalidation -eq 'snapshot expired' -and
        $listed.overflows -eq $Prior.overflows
    if ((!$expired -and !(Test-ReadReset $Prior $listed -DeferredDelete)) -or
        $listed.baselineStarts -ne $Prior.baselineStarts + 1 -or
        $listed.indexMisses -le $Prior.indexMisses) {
        throw "Unexpected loss of worktree cache during ls-files. $($listed | ConvertTo-Json -Compress)"
    }
    $restored = Get-HotReadStats {
        & $ReadStatus
        Get-Stats
    }
    if ($restored.pid -ne $Prior.pid -or !$restored.observedAt -or
        $restored.baselineStarts -ne $listed.baselineStarts -or
        $restored.overflows -ne $listed.overflows) {
        throw 'Failed to restore the cache after ls-files'
    }
}

# Validate the snapshot we already have, without issuing another request.
function Assert-CacheCounters($Stats) {
    if ($Stats.hits -ne $Stats.trackedHits + $Stats.directoryHits + $Stats.indexHits -or
        $Stats.misses -ne $Stats.trackedMisses + $Stats.directoryMisses + $Stats.indexMisses -or
        $Stats.directoryRefreshes -gt $Stats.directoryHits -or
        $Stats.cleanEntries -gt $Stats.indexEntries -or
        $Stats.generation -ne $Stats.baselineStarts + $Stats.indexTransitions) {
        throw "Inconsistent cache counters for daemon $($Stats.pid)"
    }
}

# Benchmarks can target older builds where --json already returned all counters.
$statsQueries = @{}
function Get-Stats([string]$Directory = $repo, [string]$Program = $Exe, [switch]$Wait,
    [hashtable]$Environment = @{}) {
    if (!$statsQueries.ContainsKey($Program)) {
        $command = if ([IO.Path]::GetFileName($Program) -eq 'git.exe') { 'fastgit' } else { 'self' }
        $query = $command, 'stats'
        # cmd/git.exe carries Git's version, e.g. 2.56.1.windows.2.
        if ($command -eq 'fastgit' -or
            [version][Diagnostics.FileVersionInfo]::GetVersionInfo($Program).FileVersion -ge [version]'0.5.8') {
            $query += '--full'
        }
        $statsQueries[$Program] = $query + '--json'
    }
    $query = $statsQueries[$Program]
    if ($Wait) {
        $query = $query[0], 'stats', '--wait', '--full', '--json'
        # The service allows three minutes each for the owner and worker.
        $result = Invoke-Program $Program $query $Directory $Environment -TimeoutMs 370000
    } else {
        $result = Invoke-Program $Program $query $Directory $Environment
    }
    $stats = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
    if ($Wait -and $stats.running -and ($stats.rebuilding -isnot [bool] -or $stats.rebuilding)) {
        throw "Daemon returned before finishing the rebuild in $Directory"
    }
    if ($stats.running -and $stats.PSObject.Properties['directoryRefreshes'] -and
        $stats.PSObject.Properties['indexTransitions']) {
        Assert-CacheCounters $stats
    }
    $stats
}

function Remove-TestSandbox([string[]]$Directories) {
    $path = [IO.Path]::GetFullPath($sandbox)
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
    if ([IO.Path]::GetDirectoryName($path) -ne $temp -or [IO.Path]::GetFileName($path) -notmatch '^FastGit-test-[a-f0-9-]{36}$') {
        throw "Unexpected test directory $path"
    }
    foreach ($dir in $Directories) {
        if (Test-Path -LiteralPath "$dir/.git") {
            try {
                if ((Get-Stats $dir).running) {
                    $null = Invoke-Program $Exe @($statsQueries[$Exe][0], 'stop') $dir
                }
            } catch { Write-Warning "Failed to stop test daemon in $dir. $_" }
        }
    }
    # Windows 上的 Git 对象文件可能只读. 仅清理本次创建的目录.
    foreach ($file in [IO.Directory]::EnumerateFiles($path, '*', [IO.SearchOption]::AllDirectories)) {
        if ([IO.File]::GetAttributes($file) -band [IO.FileAttributes]::ReadOnly) {
            [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
        }
    }
    # Windows can briefly retain the last directory handle even after
    # the test processes exit. Retry only sharing violations on the
    # verified sandbox, never access denial or a different target.
    for ($attempt = 0; ; $attempt++) {
        try {
            [IO.Directory]::Delete($path, $true)
            break
        } catch [IO.IOException] {
            $code = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($attempt -ge 5 -or $code -ne 32) { throw }
            [Threading.Thread]::Sleep(50 * ($attempt + 1))
        }
    }
}
