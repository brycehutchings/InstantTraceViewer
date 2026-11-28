# Perfetto test corpus

Instant Trace Viewer's Perfetto parser ([src/Common/Perfetto](../../src/Common/Perfetto)) is checked against Perfetto's
reference implementation, [trace_processor](https://perfetto.dev/docs/analysis/trace-processor), using a pinned set of
traces from Perfetto's own test data. `PerfettoCorpusTests` loads each trace with `PerfettoPacketProcessor` and
compares the number of slices, counter values and log messages (grouped by name or priority) with trace_processor's
results.

The traces (~215 MB) and the expected results are not checked in. They are cached in `.perfetto-corpus/` at the repo
root (git-ignored), or the directory in the `ITV_PERFETTO_CORPUS` environment variable. Without them, the corpus tests
are skipped (reported as inconclusive).

## Usage

```powershell
# Download the traces and generate the expected results with the pinned trace_processor_shell release.
./tools/PerfettoCorpus/PerfettoCorpus.ps1 -Download -UpdateExpected

# Run only the corpus tests.
dotnet test src/UnitTests/UnitTests.csproj --filter TestCategory=PerfettoCorpus

# Add traces from Perfetto's test/data (at the perfettoRevision in corpus.json), then download them and generate the expected results.
./tools/PerfettoCorpus/PerfettoCorpus.ps1 -Add android_postboot_unlock.pftrace -Download -UpdateExpected
```

- [corpus.json](corpus.json) lists the traces and their sha256. Perfetto only checks in `test/data/<name>.sha256`;
  the trace itself is downloaded from `https://storage.googleapis.com/perfetto/test_data/<name>-<sha256>`.
- `$TraceProcessorVersion` in [PerfettoCorpus.ps1](PerfettoCorpus.ps1) pins the trace_processor_shell release. It is
  downloaded directly from Perfetto's release artifacts (no Python needed). Don't use the `tools/trace_processor`
  launcher from a Perfetto tag. It downloads the previous release. After changing the version, rerun
  `-UpdateExpected` and investigate any new failures.
- Failures list the names whose counts differ the most. To dig into one, query trace_processor directly, e.g.
  `.perfetto-corpus/trace_processor_shell-<version>-<platform> -q query.sql .perfetto-corpus/<trace>`, where
  `query.sql` holds a single statement (`-q` only prints the result of the last one). Useful tables include `slice`,
  `track`, `counter`, `android_logs`, `stats` and `_trace_import_logs` (where trace_processor recorded each
  dropped or skipped packet).

## What is compared

The query in `PerfettoCorpus.ps1` and the filters in `PerfettoCorpusTests` must stay in sync.

| Kind | trace_processor | Instant Trace Viewer |
| --- | --- | --- |
| Slices | Slices on thread, async, and track event tracks | TrackEvent/FTrace records of type Begin or None (instant) |
| Counters | Track event, atrace and `battery_stats.*` counter values | Records of type Counter |
| Logs | `android_logs` rows by priority | Logcat records and TrackEvent log messages by priority |

Excluded or normalized:
- Slices that trace_processor derives from raw kernel events, which Instant Trace Viewer doesn't show: binder,
  workqueue, tipc, syscalls (`sys_*`), `scm id=*`, `mm_vmscan_*`, `kswapd_efficiency`, `dma_fence_wait` and
  trace_processor's own metatrace.
- Quotes are removed from names because trace_processor rearranges them in some atrace names.
- Unnamed counter tracks are shown as `Counter <uuid>` in Instant Trace Viewer and as an empty name in trace_processor.
- The `ScreenState`, `BatteryStatus` and `PlugType` atrace counters are not compared because trace_processor merges them
  with tracks from other data sources.
- Names are hex-encoded in the query because trace_processor_shell's CSV output doesn't escape quotes.

When trace_processor fails to load a trace (some of the clusterfuzz inputs), no expected results are written and the
test only checks that Instant Trace Viewer doesn't crash. If a trace has corrupt framing, the counts of what was read
before the corruption must still match.
