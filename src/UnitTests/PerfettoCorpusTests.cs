using System.Text;
using System.Text.Json;
using Google.Protobuf;
using InstantTraceViewer.Perfetto;

namespace UnitTests
{
    /// <summary>
    /// Compares Instant Trace Viewer's Perfetto parsing against Perfetto's trace_processor on a corpus of traces from
    /// Perfetto's own test data. The corpus is opt-in because it is large; see tools/PerfettoCorpus/README.md.
    /// Run with: dotnet test src/UnitTests --filter TestCategory=PerfettoCorpus
    /// </summary>
    [TestClass]
    [TestCategory("PerfettoCorpus")]
    public class PerfettoCorpusTests
    {
        private const int MaxReportedDifferences = 20;

        private static readonly Lazy<string> s_toolsDirectory = new(() =>
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                string candidate = Path.Combine(directory.FullName, "tools", "PerfettoCorpus");
                if (File.Exists(Path.Combine(candidate, "corpus.json")))
                {
                    return candidate;
                }
            }
            throw new InvalidOperationException("Could not find tools/PerfettoCorpus/corpus.json above the test directory.");
        });

        private static string CorpusDirectory
            => Environment.GetEnvironmentVariable("ITV_PERFETTO_CORPUS") is string directory && directory.Length > 0
                ? directory
                : Path.GetFullPath(Path.Combine(s_toolsDirectory.Value, "..", "..", ".perfetto-corpus"));

        public static IEnumerable<object[]> CorpusTraces
        {
            get
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(s_toolsDirectory.Value, "corpus.json")));
                return manifest.RootElement.GetProperty("traces").EnumerateArray()
                    .Select(trace => new object[] { trace.GetProperty("name").GetString() })
                    .ToList();
            }
        }

        private sealed record Expectations(Dictionary<string, long> Slices, Dictionary<string, long> Counters, Dictionary<string, long> Logs);

        [TestMethod]
        [DynamicData(nameof(CorpusTraces))]
        public void MatchesTraceProcessor(string traceName)
        {
            string tracePath = Path.Combine(CorpusDirectory, traceName);
            if (!File.Exists(tracePath))
            {
                Assert.Inconclusive($"{traceName} is not downloaded. Run tools/PerfettoCorpus/PerfettoCorpus.ps1 -Download -UpdateExpected.");
            }

            string expectedPath = Path.Combine(CorpusDirectory, "expected", traceName + ".json");
            Expectations expected = File.Exists(expectedPath) ? JsonSerializer.Deserialize<Expectations>(File.ReadAllText(expectedPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) : null;

            List<PerfettoRecord> records = new();
            Exception loadError = null;
            try
            {
                Load(tracePath, records);
            }
            catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidDataException)
            {
                // Corrupt framing (e.g. a truncated file or fuzzer input) stops loading and is reported to the user, but
                // what was read until then must still match. Anything else is a parser bug.
                loadError = ex;
            }

            if (expected == null)
            {
                // trace_processor can't load this trace either (e.g. a fuzzer input), so it only needs to not crash.
                return;
            }

            var failures = new StringBuilder();
            Compare(failures, "slices", expected.Slices, CountByName(records.Where(IsSlice)));
            Compare(failures, "counters", expected.Counters, CountByName(records.Where(r => r.Type == EventType.Counter && !s_promotedAtraceCounters.Contains(r.Name))));
            Compare(failures, "logs (by priority)", expected.Logs, records.Where(IsLog).GroupBy(r => ToAndroidPriority(r.Priority)).ToDictionary(g => g.Key, g => (long)g.Count()));
            if (failures.Length > 0)
            {
                Assert.Fail($"{traceName} differs from trace_processor{(loadError != null ? $" (loading stopped early: {loadError.Message})" : "")}:\n{failures}");
            }
        }

        // Loads the trace the same way PerfettoTraceSource does, including incremental release.
        private static void Load(string tracePath, List<PerfettoRecord> records)
        {
            var processor = new PerfettoPacketProcessor();
            try
            {
                using var fileStream = File.OpenRead(tracePath);
                using var stream = PerfettoTraceFile.OpenTraceStream(fileStream);
                foreach (var packet in PerfettoTraceFile.ReadPackets(stream, processor.OnMalformedPacket))
                {
                    processor.ProcessPacket(packet);
                    records.AddRange(processor.TakeReadyRecords());
                }
            }
            finally
            {
                records.AddRange(processor.TakeRecords());
            }
        }

        private static Dictionary<string, long> CountByName(IEnumerable<PerfettoRecord> records)
            => records.GroupBy(r => NormalizeName(r.Name)).ToDictionary(g => g.Key, g => (long)g.Count());

        // trace_processor rearranges quotes in some atrace names, and leaves counter tracks without a name unnamed where
        // Instant Trace Viewer shows "Counter <track uuid>".
        private static string NormalizeName(string name)
            => name == null || s_unnamedCounter.IsMatch(name) ? string.Empty : name.Replace("\"", string.Empty);

        private static readonly System.Text.RegularExpressions.Regex s_unnamedCounter = new(@"^Counter \d+$");

        // trace_processor puts these atrace counters on tracks shared with non-atrace sources, so they aren't compared.
        private static readonly HashSet<string> s_promotedAtraceCounters = ["ScreenState", "BatteryStatus", "PlugType"];

        // trace_processor represents slices and instants both as slices.
        private static bool IsSlice(PerfettoRecord record)
            => record.Source is Source.TrackEvent or Source.FTrace && record.Type is EventType.Begin or EventType.None;

        // trace_processor puts both logcat and TrackEvent log messages (whose message is the first, unnamed value) in android_logs.
        private static bool IsLog(PerfettoRecord record)
            => record.Source is not (Source.Metadata or Source.TrackEvent or Source.FTrace or Source.System)
            || (record.Source == Source.TrackEvent && record.NamedValues is [{ Name: null }, ..]);

        // trace_processor reports the raw android_LogPriority value.
        private static string ToAndroidPriority(Priority priority)
            => priority switch
            {
                Priority.Verbose => "2",
                Priority.Debug => "3",
                Priority.Info => "4",
                Priority.Warning => "5",
                Priority.Error => "6",
                _ => "7",
            };

        private static void Compare(StringBuilder failures, string kind, Dictionary<string, long> expected, Dictionary<string, long> actual)
        {
            Dictionary<string, long> normalizedExpected = expected
                .GroupBy(kv => NormalizeName(kv.Key))
                .ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value));
            var differences = normalizedExpected.Keys.Union(actual.Keys)
                .Select(key => (Key: key, Expected: normalizedExpected.GetValueOrDefault(key), Actual: actual.GetValueOrDefault(key)))
                .Where(d => d.Expected != d.Actual)
                .OrderByDescending(d => Math.Abs(d.Expected - d.Actual))
                .ThenBy(d => d.Key, StringComparer.Ordinal)
                .ToList();
            if (differences.Count == 0)
            {
                return;
            }

            failures.AppendLine($"  {kind}: trace_processor={expected.Values.Sum():N0} itv={actual.Values.Sum():N0}, {differences.Count:N0} names differ:");
            foreach (var (key, expectedCount, actualCount) in differences.Take(MaxReportedDifferences))
            {
                failures.AppendLine($"    '{Truncate(key)}': trace_processor={expectedCount:N0} itv={actualCount:N0}");
            }
        }

        private static string Truncate(string value) => value.Length > 100 ? value[..100] + "..." : value;
    }
}
