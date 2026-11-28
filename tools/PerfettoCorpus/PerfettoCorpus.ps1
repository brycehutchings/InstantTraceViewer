<#
.SYNOPSIS
    Manages the Perfetto trace corpus used by the PerfettoCorpusTests unit tests.

.DESCRIPTION
    The corpus is a pinned subset of Perfetto's own test data (https://github.com/google/perfetto/tree/main/test/data).
    Perfetto checks in only <name>.sha256 files; the traces live in a public GCS bucket, content-addressed by sha256.

    -Download        Downloads the traces listed in corpus.json into the cache directory (skips existing files).
    -UpdateExpected  Runs Perfetto's trace_processor on each trace and writes <cache>/expected/<name>.json, the reference
                     results the unit tests compare against. Downloads the trace_processor_shell release pinned by
                     $TraceProcessorVersion so results are reproducible.
    -Add <names>     Adds traces from the Perfetto repo's test/data to corpus.json (looks up their sha256 on GitHub).

    The cache directory defaults to <repo>/.perfetto-corpus (git-ignored) and can be overridden with the
    ITV_PERFETTO_CORPUS environment variable, which the unit tests also honor.

.EXAMPLE
    ./tools/PerfettoCorpus/PerfettoCorpus.ps1 -Download -UpdateExpected
    dotnet test src/UnitTests --filter TestCategory=PerfettoCorpus

.EXAMPLE
    ./tools/PerfettoCorpus/PerfettoCorpus.ps1 -Add android_postboot_unlock.pftrace -Download -UpdateExpected
#>
[CmdletBinding()]
param(
    [switch]$Download,
    [switch]$UpdateExpected,
    [string[]]$Add,
    [string]$CorpusDir = $(if ($env:ITV_PERFETTO_CORPUS) { $env:ITV_PERFETTO_CORPUS } else { Join-Path $PSScriptRoot '..\..\.perfetto-corpus' })
)

$ErrorActionPreference = 'Stop'
$TraceProcessorVersion = 'v59.1'
$manifestPath = Join-Path $PSScriptRoot 'corpus.json'
$bucketUrl = 'https://storage.googleapis.com/perfetto/test_data'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
New-Item -ItemType Directory -Force $CorpusDir | Out-Null
$CorpusDir = (Resolve-Path $CorpusDir).Path
$expectedDir = Join-Path $CorpusDir 'expected'

if ($Add) {
    foreach ($name in $Add) {
        if ($manifest.traces | Where-Object name -eq $name) {
            Write-Host "$name is already in the corpus."
            continue
        }

        $sha256 = (Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/google/perfetto/$($manifest.perfettoRevision)/test/data/$name.sha256").Content.Trim()
        $manifest.traces += [pscustomobject]@{ name = $name; sha256 = $sha256 }
        Write-Host "Added $name ($sha256)"
    }

    $manifest | ConvertTo-Json -Depth 4 | Set-Content $manifestPath
}

if ($Download) {
    foreach ($trace in $manifest.traces) {
        $path = Join-Path $CorpusDir $trace.name
        if (Test-Path $path) {
            continue
        }

        Write-Host "Downloading $($trace.name)"
        $tempPath = "$path.download"
        Invoke-WebRequest -UseBasicParsing "$bucketUrl/$($trace.name)-$($trace.sha256)" -OutFile $tempPath
        $actual = (Get-FileHash $tempPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $trace.sha256) {
            Remove-Item $tempPath
            throw "sha256 mismatch for $($trace.name): expected $($trace.sha256), got $actual"
        }
        Move-Item $tempPath $path
    }
}

if ($UpdateExpected) {
    # Download the pinned trace_processor_shell release directly (the get.perfetto.dev launcher tracks the latest release).
    $platform = if ($IsLinux) { 'linux-amd64' } elseif ($IsMacOS) { 'mac-arm64' } else { 'windows-amd64' }
    $shellName = if ($platform -like 'windows*') { 'trace_processor_shell.exe' } else { 'trace_processor_shell' }
    $traceProcessor = Join-Path $CorpusDir "trace_processor_shell-$TraceProcessorVersion-$platform$([IO.Path]::GetExtension($shellName))"
    if (-not (Test-Path $traceProcessor)) {
        Invoke-WebRequest -UseBasicParsing "https://commondatastorage.googleapis.com/perfetto-luci-artifacts/$TraceProcessorVersion/$platform/$shellName" -OutFile $traceProcessor
        if ($IsLinux -or $IsMacOS) {
            chmod +x $traceProcessor
        }
    }
    Write-Host (& $traceProcessor --version | Select-Object -First 1)

    # Reference results for what Instant Trace Viewer shows: slices from track events and atrace, counters from track
    # events and atrace, and logcat messages. Slices trace_processor derives from raw kernel events (binder transactions,
    # workqueues, syscalls) or from its own metatrace are excluded since Instant Trace Viewer doesn't show raw ftrace.
    # Names are hex-encoded because trace_processor_shell doesn't escape quotes in its CSV output.
    # Keep in sync with PerfettoCorpusTests.
    $query = @'
select 'slice' as kind, hex(coalesce(s.name, '')) as name, count(*) as n
from slice s join track t on s.track_id = t.id
where (t.type in ('thread_execution', 'atrace_async_slice', 'atrace_async_slice_for_track', 'legacy_async_global_slice',
                  'legacy_async_process_slice', 'chrome_process_instant')
       or (t.type like '%track_event%' and t.type not like 'kernel_trackevent%'))
  and coalesce(s.category, '') not in ('binder', 'workqueue', 'metatrace', 'tipc')
  and not (s.category is null and t.type = 'thread_execution' and (
       s.name glob 'sys_*'                    -- raw_syscalls
    or s.name glob 'scm id=*'                 -- scm_call_start/end
    or s.name glob 'mm_vmscan_*'              -- mm_vmscan_*_begin/end
    or s.name = 'kswapd_efficiency'           -- mm_vmscan_kswapd_wake/sleep
    or s.name = 'dma_fence_wait'))            -- dma_fence_wait_start/end
group by 2
union all
select 'counter', hex(coalesce(t.name, '')), count(*)
from counter c join track t on c.track_id = t.id
where (t.type like '%counter_track_event' and t.type not like 'kernel_trackevent%')
   or t.type = 'atrace_counter'
   or (t.type = 'battery_stats' and t.name glob 'battery_stats.*')
group by 2
union all
select 'log', hex(cast(prio as text)), count(*) from android_logs group by 2
'@
    $queryPath = Join-Path $CorpusDir 'expected.sql'
    Set-Content $queryPath $query
    New-Item -ItemType Directory -Force $expectedDir | Out-Null

    foreach ($trace in $manifest.traces) {
        $path = Join-Path $CorpusDir $trace.name
        if (-not (Test-Path $path)) {
            Write-Warning "$($trace.name) is not downloaded. Run with -Download."
            continue
        }

        $expectedPath = Join-Path $expectedDir "$($trace.name).json"
        $output = & $traceProcessor -q $queryPath $path 2>$null
        if ($LASTEXITCODE -ne 0) {
            # Traces trace_processor can't load (e.g. fuzzer inputs) only need to not crash Instant Trace Viewer.
            Write-Host "$($trace.name): trace_processor failed (exit $LASTEXITCODE), no expectations written."
            Remove-Item $expectedPath -ErrorAction SilentlyContinue
            continue
        }

        # Names are case-sensitive (e.g. "FreeBuffer" and "freeBuffer" are different slices), unlike PowerShell hashtables.
        $expected = [ordered]@{
            slices = [Collections.Generic.Dictionary[string, long]]::new([StringComparer]::Ordinal)
            counters = [Collections.Generic.Dictionary[string, long]]::new([StringComparer]::Ordinal)
            logs = [Collections.Generic.Dictionary[string, long]]::new([StringComparer]::Ordinal)
        }
        foreach ($row in ($output | Out-String | ConvertFrom-Csv)) {
            $section = switch ($row.kind) { 'slice' { 'slices' } 'counter' { 'counters' } 'log' { 'logs' } }
            $name = [Text.Encoding]::UTF8.GetString([Convert]::FromHexString($row.name))
            $expected[$section][$name] = [long]$row.n
        }

        $expected | ConvertTo-Json -Depth 4 | Set-Content $expectedPath
        Write-Host ("{0}: {1} slice names, {2} counter names, {3} log priorities" -f $trace.name, $expected.slices.Count, $expected.counters.Count, $expected.logs.Count)
    }
}
