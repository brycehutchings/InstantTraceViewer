using System.Globalization;
using System.IO.Compression;
using Google.Protobuf;
using InstantTraceViewer.Adb;
using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Converts Perfetto trace packets into <see cref="PerfettoRecord"/>s. The structure follows trace_processor:
    /// packets are tokenized in arrival order (incremental state, interned data, clocks and slice nesting are per packet
    /// sequence and must be applied in the order they were written), held in a sorting stage, and finally resolved
    /// (timestamps converted, track/process/thread names looked up) and released in timestamp order.
    /// </summary>
    public class PerfettoPacketProcessor
    {
        private static readonly JsonFormatter JsonFormatter = new JsonFormatter(JsonFormatter.Settings.Default.WithIndentation());

        private const uint SeqIncrementalStateCleared = 1; // TracePacket.SequenceFlags.SEQ_INCREMENTAL_STATE_CLEARED
        private const uint SeqNeedsIncrementalState = 2; // TracePacket.SequenceFlags.SEQ_NEEDS_INCREMENTAL_STATE

        private enum NameResolution
        {
            None,
            Track, // Resolve process/thread (and counter names) from the track.
            PidTid, // Resolve process/thread names from the record's pid/tid.
        }

        private struct PendingRecord
        {
            public PerfettoRecord Record;
            public (uint ClockId, long TimestampNs)? Time; // Null means the packet had no timestamp.
            public NameResolution NameResolution;
            public ulong TrackUuid;
            public bool IsTrackCounter; // The name, unit and multiplier come from the counter track.
            public double CounterValue;
            public (int Pid, int Uid)? Producer; // The process that wrote the track event, as stamped by the tracing service.
        }

        private struct PendingSystracePoint
        {
            public (uint ClockId, long TimestampNs) Time;
            public int Tid;
            public SystracePoint Point;
            public PerfettoRecord? SystemRecord; // A record for a kernel event instead of a systrace point.
        }

        // Identifies the track that a slice begin/end nests on.
        private record struct SliceTrackKey(int Kind, ulong Id, long Extra, string Scope)
        {
            public static SliceTrackKey ForTrack(ulong trackUuid) => new(0, trackUuid, 0, null);
            public static SliceTrackKey ForLegacyThread(int tid) => new(1, 0, tid, null);
            public static SliceTrackKey ForLegacyAsync(ulong id, long localPid, string scope) => new(2, id, localPid, scope);
        }

        private readonly ClockTracker _clockTracker = new();
        private readonly TrackTracker _trackTracker;
        private readonly SystraceParser _systraceParser = new();
        private readonly Dictionary<uint, PacketSequenceState> _sequenceStates = new();
        private readonly Dictionary<SliceTrackKey, Stack<string>> _openSlices = new();
        private readonly Dictionary<uint, SortedSet<string>> _packageNamesByAppId = new();
        private readonly Dictionary<int, string> _uidNames = new();

        // The resolved timestamp of the packet currently being processed.
        private (uint ClockId, long TimestampNs)? _currentPacketTime;
        private (int Pid, int Uid)? _currentTrackEventProducer;
        private long? _earliestBootTimestampNs;

        private List<PendingRecord> _pendingRecords = new();
        private List<PendingSystracePoint> _pendingFtracePrints = new();

        // Like trace_processor, ftrace data from before tracing started (left over in the kernel buffers from earlier
        // sessions) is dropped, unless the config asks to preserve the ftrace buffer. Data from before all per-CPU buffers
        // have valid data is also dropped, since slices could begin on one CPU and end on another whose data was lost.
        private (uint ClockId, long TimestampNs)? _tracingStarted;
        private bool _preserveFtraceBuffer;
        private readonly Dictionary<uint, (uint ClockId, long TimestampNs)> _ftraceCpuDataStart = new();

        // Incremental release state. Records already shown can't be reordered, so records are held until no older record
        // can still arrive. When a flush completes, every producer has committed the data it wrote before the flush
        // started, so once that data has been read (a "read buffers completed" service event), records older than the
        // flush's start can be released. Some producers stamp events slightly in the past (hundreds of milliseconds on a
        // Quest 3), so a slack is subtracted. All of this is in BOOTTIME, the clock service events are stamped with.
        // Unlike trace_processor's TraceSorter, which releases by arrival order, this cuts by timestamp, so records
        // committed just after a read don't end up behind newer records that were already released.
        private const long ReleaseSlackNs = 500_000_000;
        private readonly Queue<long> _flushStartedBootNs = new(); // Start times of flushes that haven't completed yet.
        private long? _completedFlushStartedBootNs;
        private long? _releaseCutoffBootNs;
        private bool _releaseCutoffAdvanced;

        // Fallback for traces whose service events have no timestamps, like trace_processor's TraceSorter: once at least
        // two flushes have completed since the last release, a "read buffers completed" service event makes everything
        // that arrived before the previous release point final. Positions are counts of the pending lists above.
        private (int Records, int FtracePrints) _releaseCandidatePosition;
        private (int Records, int FtracePrints) _releasedPosition;
        private int _flushesSinceRelease;
        private DateTime _latestTakenTimestamp = DateTime.MinValue;

        public PerfettoPacketProcessor()
        {
            _trackTracker = new TrackTracker(_clockTracker);
        }

        /// <summary>
        /// True once a "read buffers completed" service event has been seen, meaning incremental release is possible.
        /// </summary>
        public bool HasSeenReadBuffersCompleted { get; private set; }

        /// <summary>
        /// The number of taken records whose timestamp was older than a record taken in an earlier call.
        /// </summary>
        public int LateRecordCount { get; private set; }

        /// <summary>
        /// The number of packets skipped because they depended on incremental state that was lost along with dropped packets.
        /// </summary>
        public int SkippedPacketCount { get; private set; }

        /// <summary>
        /// The number of packets skipped because they couldn't be decoded.
        /// </summary>
        public int MalformedPacketCount { get; private set; }

        public void OnMalformedPacket(Exception exception) => MalformedPacketCount++;

        /// <summary>
        /// The number of track events dropped because their track's parent hierarchy is invalid (e.g. a missing parent track).
        /// </summary>
        public int InvalidTrackEventCount { get; private set; }

        public void ProcessPacket(TracePacket packet)
        {
            if (packet.HasCompressedPackets)
            {
                // Zlib-compressed packets, encoded like a Trace message.
                List<TracePacket> innerPackets;
                try
                {
                    using var compressedStream = new MemoryStream(packet.CompressedPackets.ToByteArray());
                    using var zlibStream = new ZLibStream(compressedStream, CompressionMode.Decompress);
                    innerPackets = PerfettoTraceFile.ReadPackets(zlibStream, OnMalformedPacket).ToList();
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidProtocolBufferException)
                {
                    OnMalformedPacket(ex);
                    return;
                }

                foreach (var innerPacket in innerPackets)
                {
                    ProcessPacket(innerPacket);
                }
                return;
            }

            PacketSequenceState sequenceState = GetSequenceState(packet.TrustedPacketSequenceId);
            if (packet.IncrementalStateCleared || (packet.SequenceFlags & SeqIncrementalStateCleared) != 0)
            {
                sequenceState.OnIncrementalStateCleared();
            }
            else if (packet.PreviousPacketDropped)
            {
                sequenceState.OnPacketLoss();
            }

            // The order follows trace_processor's ProtoTraceReader: defaults always apply, interned data only while the
            // sequence's incremental state is valid (it could otherwise be mixed with stale data), clocks always apply.
            if (packet.TracePacketDefaults != null)
            {
                sequenceState.SetDefaults(packet.TracePacketDefaults);
            }

            if (packet.InternedData != null && sequenceState.IsIncrementalStateValid)
            {
                sequenceState.AddInternedData(packet.InternedData);
            }

            if (packet.ClockSnapshot != null)
            {
                _clockTracker.AddSnapshot(packet.ClockSnapshot);
                sequenceState.AddClockSnapshot(packet.ClockSnapshot, _clockTracker);
            }

            // Skip packets that depend on incremental state (e.g. interned data) that may have been lost.
            if ((packet.SequenceFlags & SeqNeedsIncrementalState) != 0 && !sequenceState.IsIncrementalStateValid)
            {
                SkippedPacketCount++;
                return;
            }

            if (packet.ThreadDescriptor != null)
            {
                sequenceState.SetLegacyThreadDescriptor(packet.ThreadDescriptor);
            }

            _currentPacketTime = sequenceState.ResolveTimestamp(packet, _clockTracker);
            if (_currentPacketTime is { ClockId: (uint)BuiltinClock.Boottime } bootTime && (!_earliestBootTimestampNs.HasValue || bootTime.TimestampNs < _earliestBootTimestampNs))
            {
                _earliestBootTimestampNs = bootTime.TimestampNs;
            }

            switch (packet.DataCase)
            {
                case TracePacket.DataOneofCase.ServiceEvent:
                    if (packet.ServiceEvent.TracingStarted && _currentPacketTime.HasValue)
                    {
                        _tracingStarted = _currentPacketTime;
                    }
                    ProcessServiceEvent(packet.ServiceEvent);
                    break;
                case TracePacket.DataOneofCase.SystemInfo:
                    AddMetadataRecord("SystemInfo", JsonFormatter.Format(packet.SystemInfo));
                    break;
                case TracePacket.DataOneofCase.TraceConfig:
                    _preserveFtraceBuffer |= packet.TraceConfig.DataSources.Any(d => d.Config?.FtraceConfig?.PreserveFtraceBuffer == true);
                    AddMetadataRecord("TraceConfig", JsonFormatter.Format(packet.TraceConfig));
                    break;
                case TracePacket.DataOneofCase.ProcessTree:
                    _trackTracker.AddProcessTree(packet.ProcessTree, _currentPacketTime);
                    break;
                case TracePacket.DataOneofCase.PackagesList:
                    ProcessPackagesList(packet.PackagesList);
                    break;
                case TracePacket.DataOneofCase.TrackDescriptor:
                    _trackTracker.AddTrackDescriptor(packet.TrackDescriptor, _currentPacketTime);
                    break;
                case TracePacket.DataOneofCase.ProcessDescriptor:
                    _trackTracker.AddProcessDescriptor(packet.ProcessDescriptor, _currentPacketTime);
                    break;
                case TracePacket.DataOneofCase.ThreadDescriptor:
                    _trackTracker.AddThreadDescriptor(packet.ThreadDescriptor, _currentPacketTime);
                    break;
                case TracePacket.DataOneofCase.TrackEvent:
                    _currentTrackEventProducer = packet.HasTrustedPid && packet.HasTrustedUid ? (packet.TrustedPid, packet.TrustedUid) : null;
                    ProcessTrackEvent(packet.TrackEvent, sequenceState);
                    _currentTrackEventProducer = null;
                    break;
                case TracePacket.DataOneofCase.AndroidLog:
                    ProcessAndroidLog(packet.AndroidLog);
                    break;
                case TracePacket.DataOneofCase.FtraceEvents:
                    ProcessFtraceBundle(packet.FtraceEvents);
                    break;
            }
        }

        private PacketSequenceState GetSequenceState(uint trustedPacketSequenceId)
        {
            if (!_sequenceStates.TryGetValue(trustedPacketSequenceId, out PacketSequenceState state))
            {
                state = new PacketSequenceState();
                _sequenceStates.Add(trustedPacketSequenceId, state);
            }
            return state;
        }

        /// <summary>
        /// Returns all pending records sorted by timestamp.
        /// </summary>
        public List<PerfettoRecord> TakeRecords(CancellationToken cancellationToken = default)
        {
            _flushesSinceRelease = 0;
            _releaseCutoffAdvanced = false;
            return TakeRecords((_pendingRecords.Count, _pendingFtracePrints.Count), cancellationToken);
        }

        /// <summary>
        /// Returns the pending records which Perfetto's service events indicate can no longer be preceded by records
        /// yet to arrive, sorted by timestamp. Returns an empty list if none are ready.
        /// </summary>
        public List<PerfettoRecord> TakeReadyRecords(CancellationToken cancellationToken = default)
        {
            if (!_releaseCutoffBootNs.HasValue)
            {
                return _releasedPosition == (0, 0) ? new List<PerfettoRecord>() : TakeRecords(_releasedPosition, cancellationToken);
            }

            if (!_releaseCutoffAdvanced)
            {
                return new List<PerfettoRecord>();
            }

            _releaseCutoffAdvanced = false;
            long cutoff = _releaseCutoffBootNs.Value;

            // Records without a timestamp, or whose clock can't be converted, are released rather than held forever.
            bool IsReady((uint ClockId, long TimestampNs)? time) => ToBootTimeNs(time) is not long bootNs || bootNs < cutoff;
            List<PendingRecord> readyRecords = TakeWhere(_pendingRecords, r => IsReady(r.Time));
            List<PendingSystracePoint> readyFtracePrints = TakeWhere(_pendingFtracePrints, p => IsReady(p.Time));
            return TakeRecords(readyRecords, readyFtracePrints, cancellationToken);
        }

        // Removes the items matching the predicate from the list, preserving the order of both.
        private static List<T> TakeWhere<T>(List<T> pending, Func<T, bool> predicate)
        {
            var taken = new List<T>();
            int kept = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                if (predicate(pending[i]))
                {
                    taken.Add(pending[i]);
                }
                else
                {
                    pending[kept++] = pending[i];
                }
            }
            pending.RemoveRange(kept, pending.Count - kept);
            return taken;
        }

        private long? ToBootTimeNs((uint ClockId, long TimestampNs)? time)
            => time.HasValue && _clockTracker.TryConvert(time.Value.ClockId, time.Value.TimestampNs, (uint)BuiltinClock.Boottime, out long bootNs)
                ? bootNs : null;

        private void ProcessServiceEvent(TracingServiceEvent serviceEvent)
        {
            long? eventBootNs = ToBootTimeNs(_currentPacketTime);
            if (serviceEvent.FlushStarted)
            {
                if (eventBootNs.HasValue)
                {
                    _flushStartedBootNs.Enqueue(eventBootNs.Value);
                }
            }
            else if (serviceEvent.AllDataSourcesFlushed)
            {
                _flushesSinceRelease++;

                // The service also reports a flush as completed when it times out (5 seconds later, while some producer
                // may still hold uncommitted data), so the flush's start is the safe bound. Pairing with the oldest
                // outstanding start is conservative even if flushes complete out of order. Older services don't emit
                // FlushStarted, so fall back to when the flush completed.
                long? flushBootNs = _flushStartedBootNs.TryDequeue(out long startedBootNs) ? startedBootNs : eventBootNs;
                if (flushBootNs.HasValue)
                {
                    _completedFlushStartedBootNs = flushBootNs;
                }
            }
            else if (serviceEvent.ReadTracingBuffersCompleted)
            {
                HasSeenReadBuffersCompleted = true;
                if (_completedFlushStartedBootNs.HasValue)
                {
                    long cutoff = _completedFlushStartedBootNs.Value - ReleaseSlackNs;
                    if (cutoff > (_releaseCutoffBootNs ?? long.MinValue))
                    {
                        _releaseCutoffBootNs = cutoff;
                        _releaseCutoffAdvanced = true;
                    }
                }
                else if (_flushesSinceRelease >= 2)
                {
                    _releasedPosition = _releaseCandidatePosition;
                    _releaseCandidatePosition = (_pendingRecords.Count, _pendingFtracePrints.Count);
                    _flushesSinceRelease = 0;
                }
            }
        }

        private List<PerfettoRecord> TakeRecords((int Records, int FtracePrints) position, CancellationToken cancellationToken)
        {
            List<PendingRecord> pendingRecords = _pendingRecords.GetRange(0, position.Records);
            List<PendingSystracePoint> pendingFtracePrints = _pendingFtracePrints.GetRange(0, position.FtracePrints);
            _pendingRecords.RemoveRange(0, position.Records);
            _pendingFtracePrints.RemoveRange(0, position.FtracePrints);

            static (int, int) Subtract((int Records, int FtracePrints) a, (int Records, int FtracePrints) b)
                => (Math.Max(0, a.Records - b.Records), Math.Max(0, a.FtracePrints - b.FtracePrints));
            _releasedPosition = Subtract(_releasedPosition, position);
            _releaseCandidatePosition = Subtract(_releaseCandidatePosition, position);

            return TakeRecords(pendingRecords, pendingFtracePrints, cancellationToken);
        }

        private List<PerfettoRecord> TakeRecords(List<PendingRecord> pendingRecords, List<PendingSystracePoint> pendingFtracePrints, CancellationToken cancellationToken)
        {
            ParseSystracePoints(pendingRecords, pendingFtracePrints, cancellationToken);

            var records = new List<PerfettoRecord>(pendingRecords.Count);
            for (int i = 0; i < pendingRecords.Count; i++)
            {
                if (i % 4096 == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                // Validated at take time since parent track descriptors may arrive after the event.
                if (pendingRecords[i].NameResolution == NameResolution.Track && !_trackTracker.IsTrackHierarchyValid(pendingRecords[i].TrackUuid))
                {
                    InvalidTrackEventCount++;
                    continue;
                }

                PerfettoRecord record = ResolvePendingRecord(pendingRecords[i]);
                if (record.Timestamp < _latestTakenTimestamp)
                {
                    LateRecordCount++;
                }

                records.Add(record);
            }

            // Stable sort so that records with equal timestamps stay in arrival order.
            List<PerfettoRecord> sortedRecords = records.OrderBy(r => r.Timestamp).ToList();
            if (sortedRecords.Count > 0 && sortedRecords[^1].Timestamp > _latestTakenTimestamp)
            {
                _latestTakenTimestamp = sortedRecords[^1].Timestamp;
            }

            return sortedRecords;
        }

        private DateTime ToDateTime((uint ClockId, long TimestampNs)? time)
            => time.HasValue
                ? _clockTracker.ToDateTime(time.Value.ClockId, time.Value.TimestampNs)
                // Packets like SystemInfo and TraceConfig have no timestamp so they are shown with the earliest timestamp.
                : _clockTracker.ToDateTime((uint)BuiltinClock.Boottime, _earliestBootTimestampNs ?? 0);

        private PerfettoRecord ResolvePendingRecord(in PendingRecord pendingRecord)
        {
            PerfettoRecord record = pendingRecord.Record;
            record.Timestamp = ToDateTime(pendingRecord.Time);

            if (pendingRecord.NameResolution == NameResolution.Track)
            {
                TrackTracker.ResolvedTrack? track = _trackTracker.ResolveTrack(pendingRecord.TrackUuid);
                if (track.HasValue)
                {
                    record.Pid = track.Value.Pid ?? record.Pid;
                    record.Tid = track.Value.Tid ?? record.Tid;
                }

                if (pendingRecord.IsTrackCounter)
                {
                    ResolveTrackCounter(ref record, pendingRecord, track);
                }
                else if (track is { IsThreadTrack: false, TrackName: not null })
                {
                    // Slices on process-scoped or global tracks (e.g. async slices) are identified by their track's name.
                    record.NamedValues = [new NamedValue("track", track.Value.TrackName), .. record.NamedValues ?? []];
                }
            }

            if (pendingRecord.NameResolution != NameResolution.None)
            {
                if (record.Pid <= 0 && record.Tid > 0)
                {
                    record.Pid = _trackTracker.GetThreadPid(record.Tid, record.Timestamp) ?? record.Pid;
                }

                record.ProcessName = record.Pid > 0 ? _trackTracker.GetProcessName(record.Pid, record.Timestamp) : null;
                record.ThreadName = record.Tid > 0 ? _trackTracker.GetThreadName(record.Tid, record.Timestamp) : null;

                // Logcat messages have their own UID. Track events are usually emitted by their own process, whose UID the
                // tracing service stamps on each packet. Otherwise it comes from the process tree (linux.process_stats).
                if (!record.Uid.HasValue && pendingRecord.Producer is (int producerPid, int producerUid) && producerPid == record.Pid)
                {
                    record.Uid = producerUid;
                }

                record.Uid ??= record.Pid > 0 ? _trackTracker.GetProcessUid(record.Pid, record.Timestamp) : null;
            }

            record.UidName = record.Uid.HasValue ? GetUidName(record.Uid.Value) : null;
            return record;
        }

        private string GetUidName(int uid)
        {
            if (!_uidNames.TryGetValue(uid, out string name))
            {
                // Like logcat windows, system UIDs (shared by many packages) are shown by their AID name, and apps by
                // their package names when the trace has them (android.packages_list).
                uint appId = AndroidUid.GetAppId((uint)uid);
                bool isKnownSystemUid = appId < 10000 && AndroidUid.KnownSystemNames.ContainsKey(appId);
                name = !isKnownSystemUid && _packageNamesByAppId.TryGetValue(appId, out SortedSet<string> packageNames)
                    ? string.Join(", ", packageNames)
                    : AndroidUid.FormatUserName((uint)uid);
                _uidNames.Add(uid, name);
            }

            return name;
        }

        private void ProcessPackagesList(PackagesList packagesList)
            => AddPackages(packagesList.Packages
                .Where(package => package.HasName && package.HasUid)
                .Select(package => new AdbPackage { PackageName = package.Name, Uid = (uint)package.Uid }));

        /// <summary>
        /// Adds the package names that app UIDs are shown with, like the android.packages_list data source does. Live sessions
        /// without that data source use this to get them from the device, like logcat windows do.
        /// </summary>
        public void AddPackages(IEnumerable<AdbPackage> packages)
        {
            foreach (var package in packages)
            {
                uint appId = AndroidUid.GetAppId(package.Uid);
                if (!_packageNamesByAppId.TryGetValue(appId, out SortedSet<string> names))
                {
                    names = new SortedSet<string>(StringComparer.Ordinal);
                    _packageNamesByAppId.Add(appId, names);
                }

                names.Add(package.PackageName);
            }

            _uidNames.Clear();
        }

        private static void ResolveTrackCounter(ref PerfettoRecord record, in PendingRecord pendingRecord, TrackTracker.ResolvedTrack? track)
        {
            CounterDescriptor counter = track?.Counter;
            double value = pendingRecord.CounterValue;
            if (counter?.HasUnitMultiplier == true && counter.UnitMultiplier != 0)
            {
                value *= counter.UnitMultiplier;
            }

            string unit = counter == null ? null
                : !string.IsNullOrEmpty(counter.UnitName) ? counter.UnitName
                : (counter.HasUnit ? counter.Unit : counter.Type switch
                {
                    CounterDescriptor.Types.BuiltinCounterType.CounterThreadTimeNs => CounterDescriptor.Types.Unit.TimeNs,
                    CounterDescriptor.Types.BuiltinCounterType.CounterThreadInstructionCount => CounterDescriptor.Types.Unit.Count,
                    _ => CounterDescriptor.Types.Unit.Unspecified,
                }) switch
                {
                    CounterDescriptor.Types.Unit.TimeNs => "ns",
                    CounterDescriptor.Types.Unit.SizeBytes => "bytes",
                    _ => null,
                };

            record.Name = track?.TrackName
                ?? (counter?.Type switch
                {
                    CounterDescriptor.Types.BuiltinCounterType.CounterThreadTimeNs => "thread_time",
                    CounterDescriptor.Types.BuiltinCounterType.CounterThreadInstructionCount => "thread_instruction_count",
                    _ => $"Counter {pendingRecord.TrackUuid}",
                });

            List<NamedValue> namedValues = [new NamedValue("value", value)];
            if (unit != null)
            {
                namedValues.Add(new NamedValue("unit", unit));
            }
            record.NamedValues = [.. namedValues, .. record.NamedValues ?? []];

            // Counter values don't carry categories; the counter's descriptor does.
            if (record.Category == null && counter?.Categories.Count > 0)
            {
                record.Category = string.Join(",", counter.Categories);
            }
        }

        private void AddPendingRecord(PerfettoRecord record, NameResolution nameResolution = NameResolution.None, ulong trackUuid = 0, (uint ClockId, long TimestampNs)? time = null)
        {
            _pendingRecords.Add(new PendingRecord
            {
                Record = record,
                Time = time ?? _currentPacketTime,
                NameResolution = nameResolution,
                TrackUuid = trackUuid,
                Producer = _currentTrackEventProducer,
            });
        }

        private void AddMetadataRecord(string name, string json)
        {
            AddPendingRecord(new PerfettoRecord
            {
                Source = Source.Metadata,
                Name = name,
                Priority = Priority.Info,
                NamedValues = [new NamedValue(null, json)],
            });
        }

        private void ProcessFtraceBundle(FtraceEventBundle bundle)
        {
            // Event timestamps are in the ftrace clock, which is boottime unless the bundle says otherwise.
            uint clockId = (uint)BuiltinClock.Boottime;
            long offsetNs = 0;
            if (bundle.FtraceClock == FtraceClock.MonoRaw)
            {
                clockId = (uint)BuiltinClock.MonotonicRaw;
            }
            else if (bundle.FtraceClock != FtraceClock.Unspecified && bundle.HasFtraceTimestamp && bundle.HasBootTimestamp)
            {
                // The "global" and "local" clocks don't match any clock_gettime domain, so the bundle includes a sample of
                // both the ftrace clock and boottime taken at the same instant.
                offsetNs = bundle.BootTimestamp - bundle.FtraceTimestamp;
            }

            // The first bundle of each CPU says from when that CPU's data is complete (perfetto v44+).
            if (!_ftraceCpuDataStart.ContainsKey(bundle.Cpu) && (bundle.HasPreviousBundleEndTimestamp || bundle.HasLastReadEventTimestamp))
            {
                ulong dataStart = bundle.HasPreviousBundleEndTimestamp ? bundle.PreviousBundleEndTimestamp : bundle.LastReadEventTimestamp;
                _ftraceCpuDataStart[bundle.Cpu] = (clockId, (long)dataStart + offsetNs);
            }

            foreach (var e in bundle.Event)
            {
                if (!e.HasTimestamp)
                {
                    continue;
                }

                var time = (clockId, (long)e.Timestamp + offsetNs);
                int tid = (int)e.Pid; // The kernel's pid is the thread id.

                // Systrace slices must be matched in timestamp order, which isn't guaranteed across bundles, so they are
                // parsed when records are taken. Kernel drivers emit systrace-style events through dedicated events,
                // which trace_processor parses like trace_marker writes.
                SystracePoint? point = e.EventCase switch
                {
                    FtraceEvent.EventOneofCase.Print when e.Print.HasBuf => SystraceParser.ParsePrint(e.Print.Buf),
                    FtraceEvent.EventOneofCase.Zero => ParseZeroEvent(e.Zero),
                    FtraceEvent.EventOneofCase.TracingMarkWrite when e.TracingMarkWrite.HasTraceBegin =>
                        KernelSystracePoint('\0', e.TracingMarkWrite.TraceBegin != 0, e.TracingMarkWrite.TraceName, e.TracingMarkWrite.Pid, 0),
                    FtraceEvent.EventOneofCase.SdeTracingMarkWrite when e.SdeTracingMarkWrite.HasTraceType || e.SdeTracingMarkWrite.HasTraceBegin =>
                        KernelSystracePoint((char)e.SdeTracingMarkWrite.TraceType, e.SdeTracingMarkWrite.TraceBegin != 0, e.SdeTracingMarkWrite.TraceName, e.SdeTracingMarkWrite.Pid, e.SdeTracingMarkWrite.Value),
                    FtraceEvent.EventOneofCase.SamsungTracingMarkWrite when e.SamsungTracingMarkWrite.HasTraceType =>
                        KernelSystracePoint((char)e.SamsungTracingMarkWrite.TraceType, false, e.SamsungTracingMarkWrite.TraceName, e.SamsungTracingMarkWrite.Pid, e.SamsungTracingMarkWrite.Value),
                    // Drivers using this event may pretend the thread is in a different process, so the tgid is only trusted for counters.
                    FtraceEvent.EventOneofCase.DpuTracingMarkWrite when e.DpuTracingMarkWrite.Type != 0 =>
                        KernelSystracePoint((char)e.DpuTracingMarkWrite.Type, false, e.DpuTracingMarkWrite.Name, e.DpuTracingMarkWrite.Type == 'C' ? e.DpuTracingMarkWrite.Pid : 0, e.DpuTracingMarkWrite.Value),
                    FtraceEvent.EventOneofCase.G2DTracingMarkWrite when e.G2DTracingMarkWrite.Type != 0 =>
                        KernelSystracePoint((char)e.G2DTracingMarkWrite.Type, false, e.G2DTracingMarkWrite.Name, e.G2DTracingMarkWrite.Pid, e.G2DTracingMarkWrite.Value),
                    FtraceEvent.EventOneofCase.MaliTracingMarkWrite when e.MaliTracingMarkWrite.Type != 0 =>
                        KernelSystracePoint((char)e.MaliTracingMarkWrite.Type, false, e.MaliTracingMarkWrite.Name, e.MaliTracingMarkWrite.Pid, e.MaliTracingMarkWrite.Value),
                    FtraceEvent.EventOneofCase.LwisTracingMarkWrite when e.LwisTracingMarkWrite.Type != 0 =>
                        KernelSystracePoint((char)e.LwisTracingMarkWrite.Type, false, e.LwisTracingMarkWrite.FuncName, e.LwisTracingMarkWrite.Pid, e.LwisTracingMarkWrite.Value),
                    FtraceEvent.EventOneofCase.PanelWriteGeneric when e.PanelWriteGeneric.Type != 0 =>
                        KernelSystracePoint((char)e.PanelWriteGeneric.Type, false, e.PanelWriteGeneric.Name, e.PanelWriteGeneric.Pid, e.PanelWriteGeneric.Value),
                    _ => null,
                };

                if (point.HasValue && e.HasPid)
                {
                    _pendingFtracePrints.Add(new PendingSystracePoint { Time = time, Tid = tid, Point = point.Value });
                }
                else if (ProcessKernelEvent(e, tid, time) is PerfettoRecord systemRecord)
                {
                    // Held with systrace points so that the same stale data is dropped.
                    _pendingFtracePrints.Add(new PendingSystracePoint { Time = time, Tid = tid, SystemRecord = systemRecord });
                }
            }
        }

        private const ulong CloneThread = 0x00010000; // CLONE_THREAD from the kernel's sched.h.

        // Updates process/thread names from kernel events and returns a record for the ones worth showing. Like ETW's kernel
        // process events, process start/exit are shown as Process begin/end, while threads only update names since they are
        // too noisy to show.
        private PerfettoRecord? ProcessKernelEvent(FtraceEvent e, int tid, (uint ClockId, long TimestampNs) time)
        {
            switch (e.EventCase)
            {
                case FtraceEvent.EventOneofCase.TaskNewtask:
                    {
                        // Raised by the parent thread both for new processes (fork) and new threads (clone with CLONE_THREAD).
                        int newTid = e.TaskNewtask.Pid;
                        if (newTid <= 0)
                        {
                            return null; // Kernel idle tasks created at boot.
                        }

                        int parentPid = _trackTracker.GetThreadPid(tid, DateTime.MaxValue) ?? 0;
                        if ((e.TaskNewtask.CloneFlags & CloneThread) != 0)
                        {
                            _trackTracker.StartThread(newTid, parentPid, e.TaskNewtask.Comm, time);
                            return null;
                        }

                        _trackTracker.StartProcess(newTid, e.TaskNewtask.Comm, time);
                        List<NamedValue> values = new();
                        if (parentPid > 0)
                        {
                            values.Add(new NamedValue("ParentPid", parentPid));
                        }
                        values.Add(new NamedValue("ParentTid", tid));
                        return SystemRecord("Process", newTid, newTid, EventType.Begin, values.ToArray());
                    }
                case FtraceEvent.EventOneofCase.TaskRename:
                    _trackTracker.AddThread(e.TaskRename.Pid, 0, e.TaskRename.Newcomm, time);
                    return null;
                case FtraceEvent.EventOneofCase.SchedProcessExit:
                    {
                        // Raised for each thread. The process ends with its main thread (older kernels don't say the tgid).
                        int exitingTid = e.SchedProcessExit.Pid;
                        bool isMainThread = e.SchedProcessExit.HasTgid ? e.SchedProcessExit.Tgid == exitingTid : _trackTracker.IsProcess(exitingTid);
                        return isMainThread ? SystemRecord("Process", exitingTid, exitingTid, EventType.End) : null;
                    }
                case FtraceEvent.EventOneofCase.SignalGenerate:
                    {
                        // Raised by the sending thread, so the record is for the thread the signal is sent to.
                        SignalGenerateFtraceEvent signal = e.SignalGenerate;
                        return SystemRecord("Signal generated", 0, signal.Pid, EventType.None,
                            [
                                new NamedValue("Signal", FormatSignal(signal.Sig)),
                                new NamedValue("SenderTid", tid),
                                new NamedValue("Result", signal.Result switch
                                {
                                    0 => "delivered",
                                    1 => "ignored",
                                    2 => "already_pending",
                                    3 => "overflow_fail",
                                    4 => "lose_info",
                                    _ => signal.Result.ToString(CultureInfo.InvariantCulture),
                                }),
                                new NamedValue("Group", signal.Group != 0),
                                new NamedValue("Code", signal.Code),
                            ]);
                    }
                case FtraceEvent.EventOneofCase.SignalDeliver:
                    return SystemRecord("Signal delivered", 0, tid, EventType.None,
                        [
                            new NamedValue("Signal", FormatSignal(e.SignalDeliver.Sig)),
                            new NamedValue("Code", e.SignalDeliver.Code),
                            new NamedValue("SaFlags", $"0x{e.SignalDeliver.SaFlags:X}"),
                        ]);
                case FtraceEvent.EventOneofCase.MarkVictim:
                    // The kernel's OOM killer chose this process.
                    return SystemRecord("OOM kill", e.MarkVictim.Pid, e.MarkVictim.Pid, EventType.None);
                case FtraceEvent.EventOneofCase.LowmemoryKill:
                    // The in-kernel low memory killer, used before Android's lmkd.
                    return SystemRecord("Low memory kill", e.LowmemoryKill.Pid, e.LowmemoryKill.Pid, EventType.None,
                        [
                            new NamedValue("Comm", e.LowmemoryKill.Comm),
                            new NamedValue("Free", e.LowmemoryKill.Free),
                            new NamedValue("PagecacheSize", e.LowmemoryKill.PagecacheSize),
                            new NamedValue("PagecacheLimit", e.LowmemoryKill.PagecacheLimit),
                        ]);
                case FtraceEvent.EventOneofCase.SuspendResume:
                    {
                        // Like trace_processor, the slice is named "action(val)", except timekeeping_freeze whose value is the
                        // CPU, which can differ between its begin and end.
                        string action = e.SuspendResume.Action;
                        int value = action == "timekeeping_freeze" ? 0 : e.SuspendResume.Val;
                        return SystemRecord($"{action}({value})", 0, tid, e.SuspendResume.Start != 0 ? EventType.Begin : EventType.End);
                    }
                default:
                    return null;
            }
        }

        private static PerfettoRecord SystemRecord(string name, int pid, int tid, EventType type, NamedValue[] namedValues = null)
            => new PerfettoRecord { Source = Source.System, Name = name, Pid = pid, Tid = tid, Type = type, Priority = Priority.Info, NamedValues = namedValues };

        private static readonly string[] SignalNames =
        [
            null, "SIGHUP", "SIGINT", "SIGQUIT", "SIGILL", "SIGTRAP", "SIGABRT", "SIGBUS", "SIGFPE", "SIGKILL", "SIGUSR1", "SIGSEGV",
            "SIGUSR2", "SIGPIPE", "SIGALRM", "SIGTERM", "SIGSTKFLT", "SIGCHLD", "SIGCONT", "SIGSTOP", "SIGTSTP", "SIGTTIN", "SIGTTOU",
            "SIGURG", "SIGXCPU", "SIGXFSZ", "SIGVTALRM", "SIGPROF", "SIGWINCH", "SIGIO", "SIGPWR", "SIGSYS",
        ];

        private static string FormatSignal(int signal)
            => signal > 0 && signal < SignalNames.Length ? $"{SignalNames[signal]} ({signal})" : signal.ToString(CultureInfo.InvariantCulture);

        // The flag values are defined by the msm-google kernel.
        private static SystracePoint? ParseZeroEvent(ZeroFtraceEvent zero)
        {
            char phase = (zero.Flag & 1) != 0 ? 'B' : (zero.Flag & 2) != 0 ? 'E' : (zero.Flag & 4) != 0 ? 'C' : '\0';
            return phase == '\0' ? null : new SystracePoint(phase, zero.Pid, zero.Name, zero.Value, null);
        }

        // Some versions of these events use trace_type (B/E/C/I), others only the trace_begin boolean.
        private static SystracePoint? KernelSystracePoint(char traceType, bool traceBegin, string name, int tgid, long value)
        {
            char phase = traceType == '\0' ? (traceBegin ? 'B' : 'E') : traceType;
            return phase is 'B' or 'E' or 'C' or 'I' ? new SystracePoint(phase, tgid, name, value, null) : null;
        }

        private void ParseSystracePoints(List<PendingRecord> pendingRecords, List<PendingSystracePoint> points, CancellationToken cancellationToken)
        {
            DateTime dropBefore = DateTime.MinValue;
            if (_tracingStarted.HasValue && !_preserveFtraceBuffer)
            {
                dropBefore = ToDateTime(_tracingStarted);
            }
            foreach (var dataStart in _ftraceCpuDataStart.Values)
            {
                DateTime cpuDataStart = ToDateTime(dataStart);
                if (cpuDataStart > dropBefore)
                {
                    dropBefore = cpuDataStart;
                }
            }

            foreach (var (pending, time) in points
                .Select(p => (Pending: p, Time: ToDateTime(p.Time)))
                .Where(p => p.Time >= dropBefore)
                .OrderBy(p => p.Time))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (pending.SystemRecord is PerfettoRecord systemRecord)
                {
                    pendingRecords.Add(new PendingRecord { Record = systemRecord, Time = pending.Time, NameResolution = NameResolution.PidTid });
                    continue;
                }

                if (_systraceParser.TryCreateRecord(pending.Point, pending.Tid, out PerfettoRecord record))
                {
                    pendingRecords.Add(new PendingRecord { Record = record, Time = pending.Time, NameResolution = NameResolution.PidTid });
                }

                // Android's lmkd reports kills by setting this counter to the killed pid. Like trace_processor, it is also shown
                // like the kernel's low memory kills.
                if (pending.Point is { Phase: 'C', Name: "kill_one_process", Value: > 0 and <= int.MaxValue })
                {
                    int killedPid = (int)pending.Point.Value;
                    pendingRecords.Add(new PendingRecord
                    {
                        Record = SystemRecord("Low memory kill", killedPid, killedPid, EventType.None, [new NamedValue("Killer", "lmkd")]),
                        Time = pending.Time,
                        NameResolution = NameResolution.PidTid,
                    });
                }
            }
        }

        private void ProcessTrackEvent(TrackEvent trackEvent, PacketSequenceState sequenceState)
        {
            TrackEvent.Types.LegacyEvent legacyEvent = trackEvent.LegacyEvent;
            if (trackEvent.Type == TrackEvent.Types.Type.Unspecified && legacyEvent?.HasPhase != true)
            {
                return; // Invalid, like trace_processor treats it.
            }

            TrackEventDefaults defaults = sequenceState.Defaults?.TrackEventDefaults;
            ulong? trackUuid = trackEvent.HasTrackUuid ? trackEvent.TrackUuid
                : defaults?.HasTrackUuid == true ? defaults.TrackUuid
                : null;

            // Deprecated producers associate events without a track with the sequence's ThreadDescriptor.
            ThreadDescriptor legacyThread = trackUuid == null ? sequenceState.LegacyThreadDescriptor : null;

            PerfettoRecord record = new();
            record.Source = Source.TrackEvent;
            record.Name = trackEvent.NameFieldCase switch
            {
                TrackEvent.NameFieldOneofCase.NameIid => sequenceState.GetEventName(trackEvent.NameIid),
                TrackEvent.NameFieldOneofCase.Name => trackEvent.Name,
                _ => legacyEvent?.HasNameIid == true ? sequenceState.GetEventName(legacyEvent.NameIid) : string.Empty,
            };
            record.Category = GetCategory(trackEvent, sequenceState);
            record.Pid = legacyThread?.Pid ?? 0;
            record.Tid = legacyThread?.Tid ?? 0;

            NameResolution nameResolution = trackUuid.HasValue ? NameResolution.Track : legacyThread != null ? NameResolution.PidTid : NameResolution.None;
            if (legacyEvent != null && (legacyEvent.HasPidOverride || legacyEvent.HasTidOverride))
            {
                record.Pid = legacyEvent.HasPidOverride ? legacyEvent.PidOverride : record.Pid;
                record.Tid = legacyEvent.HasTidOverride ? legacyEvent.TidOverride : record.Tid;
                nameResolution = NameResolution.PidTid;
            }

            SliceTrackKey sliceTrack = trackUuid.HasValue ? SliceTrackKey.ForTrack(trackUuid.Value)
                : legacyThread != null ? SliceTrackKey.ForLegacyThread(legacyThread.Tid)
                : SliceTrackKey.ForTrack(0); // The implicit trace-global track.

            // Like trace_processor, extra counter values are recorded before the event itself, so they are kept even if the
            // event is dropped (e.g. a slice end without a begin).
            AddExtraCounterRecords(trackEvent, defaults, record, sequenceState);

            if (trackEvent.Type == TrackEvent.Types.Type.Counter)
            {
                if (trackEvent.CounterValueFieldCase != TrackEvent.CounterValueFieldOneofCase.None && trackUuid.HasValue)
                {
                    double value = trackEvent.CounterValueFieldCase == TrackEvent.CounterValueFieldOneofCase.CounterValue ? trackEvent.CounterValue : trackEvent.DoubleCounterValue;
                    AddTrackCounterRecord(record, trackUuid.Value, value, sequenceState);
                }
                return;
            }

            bool isCompleteEvent = false;
            EventType? eventType = trackEvent.Type switch
            {
                TrackEvent.Types.Type.SliceBegin => EventType.Begin,
                TrackEvent.Types.Type.SliceEnd => EventType.End,
                TrackEvent.Types.Type.Instant => EventType.None,
                _ => GetLegacyEventType(legacyEvent, out isCompleteEvent),
            };
            if (eventType == null)
            {
                if (legacyEvent?.Phase == 'M')
                {
                    ApplyLegacyMetadataEvent(record, trackEvent, trackUuid, sequenceState);
                }
                return;
            }
            record.Type = eventType.Value;

            // Legacy async events nest on a track identified by their id rather than the event's track.
            if (legacyEvent != null && legacyEvent.IdCase != TrackEvent.Types.LegacyEvent.IdOneofCase.None && (record.Type != EventType.None || isCompleteEvent))
            {
                ulong id = legacyEvent.IdCase switch
                {
                    TrackEvent.Types.LegacyEvent.IdOneofCase.UnscopedId => legacyEvent.UnscopedId,
                    TrackEvent.Types.LegacyEvent.IdOneofCase.LocalId => legacyEvent.LocalId,
                    _ => legacyEvent.GlobalId,
                };
                sliceTrack = SliceTrackKey.ForLegacyAsync(id, legacyEvent.IdCase == TrackEvent.Types.LegacyEvent.IdOneofCase.LocalId ? record.Pid : 0, legacyEvent.IdScope);
            }

            // Slice ends usually don't repeat the name, so it comes from the matching begin on the same track.
            if (record.Type == EventType.Begin)
            {
                if (!_openSlices.TryGetValue(sliceTrack, out var stack))
                {
                    stack = new Stack<string>();
                    _openSlices.Add(sliceTrack, stack);
                }
                stack.Push(record.Name);
            }
            else if (record.Type == EventType.End)
            {
                if (!_openSlices.TryGetValue(sliceTrack, out var stack) || !stack.TryPop(out string beginName))
                {
                    // Like trace_processor, ignore ends without a begin (e.g. the begin was before the trace started).
                    return;
                }

                if (string.IsNullOrEmpty(record.Name))
                {
                    record.Name = beginName;
                }
            }

            List<NamedValue> namedValues = new();
            record.Priority = record.Type == EventType.None ? Priority.Info : Priority.Verbose;
            if (trackEvent.LogMessage != null)
            {
                AddLogMessage(ref record, namedValues, trackEvent.LogMessage, sequenceState);
            }

            foreach (var debugAnnotation in trackEvent.DebugAnnotations)
            {
                namedValues.Add(new NamedValue(DebugAnnotationFormatter.GetName(debugAnnotation, sequenceState), DebugAnnotationFormatter.GetValue(debugAnnotation, sequenceState)));
            }

            SourceLocation sourceLocation = trackEvent.SourceLocationFieldCase switch
            {
                TrackEvent.SourceLocationFieldOneofCase.SourceLocation => trackEvent.SourceLocation,
                TrackEvent.SourceLocationFieldOneofCase.SourceLocationIid => sequenceState.GetSourceLocation(trackEvent.SourceLocationIid),
                _ => null,
            };
            if (sourceLocation != null)
            {
                namedValues.Add(new NamedValue("source", FormatSourceLocation(sourceLocation)));
            }

#pragma warning disable CS0612 // Older producers use the deprecated flow id fields.
            ulong[] flowIds = [.. trackEvent.FlowIds, .. trackEvent.FlowIdsOld];
            if (flowIds.Length > 0)
            {
                namedValues.Add(new NamedValue("flow", flowIds));
            }

            ulong[] terminatingFlowIds = [.. trackEvent.TerminatingFlowIds, .. trackEvent.TerminatingFlowIdsOld];
#pragma warning restore CS0612
            if (terminatingFlowIds.Length > 0)
            {
                namedValues.Add(new NamedValue("terminating_flow", terminatingFlowIds));
            }

            record.NamedValues = namedValues.ToArray();

            ulong recordTrackUuid = trackUuid ?? 0;
            if (isCompleteEvent)
            {
                // A legacy complete ('X') event is a begin with a duration.
                record.Type = EventType.Begin;
                AddPendingRecord(record, nameResolution, recordTrackUuid);
                if (_currentPacketTime.HasValue)
                {
                    PerfettoRecord endRecord = record;
                    endRecord.Type = EventType.End;
                    AddPendingRecord(endRecord, nameResolution, recordTrackUuid,
                        (_currentPacketTime.Value.ClockId, _currentPacketTime.Value.TimestampNs + legacyEvent.DurationUs * 1000));
                }
            }
            else
            {
                AddPendingRecord(record, nameResolution, recordTrackUuid);
            }
        }

        // Legacy metadata ('M') events carry process and thread names rather than being shown.
        private void ApplyLegacyMetadataEvent(PerfettoRecord record, TrackEvent trackEvent, ulong? trackUuid, PacketSequenceState sequenceState)
        {
            DebugAnnotation annotation = trackEvent.DebugAnnotations.FirstOrDefault();
            string value = annotation?.ValueCase == DebugAnnotation.ValueOneofCase.StringValue ? annotation.StringValue : null;
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            if (trackUuid.HasValue && _trackTracker.ResolveTrack(trackUuid.Value) is TrackTracker.ResolvedTrack track)
            {
                record.Pid = track.Pid ?? record.Pid;
                record.Tid = track.Tid ?? record.Tid;
            }

            if (record.Name == "thread_name" && record.Tid > 0)
            {
                _trackTracker.AddThread(record.Tid, record.Pid, value, _currentPacketTime);
            }
            else if (record.Name == "process_name" && record.Pid > 0)
            {
                _trackTracker.AddProcess(record.Pid, value, _currentPacketTime);
            }
        }

        // Thread time, instruction counts, etc. can be attached to slice events as values for counter tracks.
        private void AddExtraCounterRecords(TrackEvent trackEvent, TrackEventDefaults defaults, PerfettoRecord eventRecord, PacketSequenceState sequenceState)
        {
            var counterRecord = new PerfettoRecord { Source = Source.TrackEvent, Pid = eventRecord.Pid, Tid = eventRecord.Tid };

            IList<ulong> trackUuids = trackEvent.ExtraCounterTrackUuids.Count > 0 ? trackEvent.ExtraCounterTrackUuids : defaults?.ExtraCounterTrackUuids ?? (IList<ulong>)[];
            for (int i = 0; i < trackEvent.ExtraCounterValues.Count && i < trackUuids.Count; i++)
            {
                AddTrackCounterRecord(counterRecord, trackUuids[i], trackEvent.ExtraCounterValues[i], sequenceState);
            }

            trackUuids = trackEvent.ExtraDoubleCounterTrackUuids.Count > 0 ? trackEvent.ExtraDoubleCounterTrackUuids : defaults?.ExtraDoubleCounterTrackUuids ?? (IList<ulong>)[];
            for (int i = 0; i < trackEvent.ExtraDoubleCounterValues.Count && i < trackUuids.Count; i++)
            {
                AddTrackCounterRecord(counterRecord, trackUuids[i], trackEvent.ExtraDoubleCounterValues[i], sequenceState);
            }
        }

        private void AddTrackCounterRecord(PerfettoRecord record, ulong trackUuid, double value, PacketSequenceState sequenceState)
        {
            // Incremental counters must be accumulated in arrival order. Their descriptor is emitted on the same sequence
            // before any values, so it is known at this point.
            if (_trackTracker.TryGetCounterDescriptor(trackUuid, out CounterDescriptor counter) && counter.IsIncremental)
            {
                value = sequenceState.AccumulateIncrementalCounter(trackUuid, value);
            }

            record.Type = EventType.Counter;
            record.Priority = Priority.Verbose;
            _pendingRecords.Add(new PendingRecord
            {
                Record = record,
                Time = _currentPacketTime,
                NameResolution = NameResolution.Track,
                TrackUuid = trackUuid,
                IsTrackCounter = true,
                CounterValue = value,
                Producer = _currentTrackEventProducer,
            });
        }

        // Returns null for phases that trace_processor doesn't import as slices (e.g. metadata, flow v1 and counters, which
        // it only keeps in its raw table).
        private static EventType? GetLegacyEventType(TrackEvent.Types.LegacyEvent legacyEvent, out bool isCompleteEvent)
        {
            isCompleteEvent = false;
            switch ((char)legacyEvent.Phase)
            {
                case 'B': // Begin
                case 'b': // Nestable async begin
                case 'S': // Async begin
                    return EventType.Begin;
                case 'E': // End
                case 'e': // Nestable async end
                case 'F': // Async end
                    return EventType.End;
                case 'X': // Complete
                    isCompleteEvent = true;
                    return EventType.None;
                case 'I': // Instant
                case 'i':
                case 'R': // Mark
                case 'n': // Nestable async instant
                case 'T': // Async step, shown as an instant like trace_processor does.
                case 'p':
                    return EventType.None;
                default:
                    return null;
            }
        }

        // Like trace_processor, interned categories come first and unknown ones are shown as "unknown(iid)".
        private static string GetCategory(TrackEvent trackEvent, PacketSequenceState sequenceState)
        {
            if (trackEvent.Categories.Count == 0 && trackEvent.CategoryIids.Count == 0)
            {
                return null;
            }

            return string.Join(",", trackEvent.CategoryIids.Select(sequenceState.GetEventCategory).Concat(trackEvent.Categories));
        }

        private static void AddLogMessage(ref PerfettoRecord record, List<NamedValue> namedValues, LogMessage logMessage, PacketSequenceState sequenceState)
        {
            record.Priority = logMessage.Prio switch
            {
                LogMessage.Types.Priority.PrioVerbose => Priority.Verbose,
                LogMessage.Types.Priority.PrioDebug => Priority.Debug,
                LogMessage.Types.Priority.PrioWarn => Priority.Warning,
                LogMessage.Types.Priority.PrioError => Priority.Error,
                LogMessage.Types.Priority.PrioFatal => Priority.Fatal,
                _ => Priority.Info,
            };

            if (logMessage.HasBodyIid)
            {
                namedValues.Add(new NamedValue(null, sequenceState.GetLogMessageBody(logMessage.BodyIid)));
            }

            if (logMessage.HasSourceLocationIid && sequenceState.GetSourceLocation(logMessage.SourceLocationIid) is SourceLocation sourceLocation)
            {
                namedValues.Add(new NamedValue("source", FormatSourceLocation(sourceLocation)));
            }
        }

        private static string FormatSourceLocation(SourceLocation sourceLocation)
        {
            string location = sourceLocation.HasLineNumber ? $"{sourceLocation.FileName}:{sourceLocation.LineNumber}" : sourceLocation.FileName;
            return string.IsNullOrEmpty(sourceLocation.FunctionName) ? location : $"{sourceLocation.FunctionName} ({location})";
        }

        private void ProcessAndroidLog(AndroidLogPacket androidLog)
        {
            foreach (var evt in androidLog.Events)
            {
                PerfettoRecord record = new();
                record.Name = evt.HasTag ? evt.Tag : string.Empty;
                record.Source = evt.LogId switch
                {
                    AndroidLogId.LidRadio => Source.LogcatRadio,
                    AndroidLogId.LidEvents => Source.LogcatEvents,
                    AndroidLogId.LidSystem => Source.LogcatSystem,
                    AndroidLogId.LidCrash => Source.LogcatCrash,
                    AndroidLogId.LidStats => Source.LogcatStats,
                    AndroidLogId.LidSecurity => Source.LogcatSecurity,
                    AndroidLogId.LidKernel => Source.LogcatKernel,
                    _ => Source.LogcatDefault,
                };
                record.Priority = evt.Prio switch
                {
                    AndroidLogPriority.PrioVerbose => Priority.Verbose,
                    AndroidLogPriority.PrioDebug => Priority.Debug,
                    AndroidLogPriority.PrioWarn => Priority.Warning,
                    AndroidLogPriority.PrioError => Priority.Error,
                    AndroidLogPriority.PrioFatal => Priority.Fatal,
                    AndroidLogPriority.PrioUnused => Priority.Verbose,
                    _ => Priority.Info, // PRIO_INFO, and like trace_processor a missing priority.
                };
                record.Pid = evt.HasPid ? evt.Pid : 0;
                record.Tid = evt.HasTid ? evt.Tid : 0;
                record.Uid = evt.HasUid ? evt.Uid : null;

                // Binary "events" buffer entries have arguments instead of a message.
                List<NamedValue> namedValues = new();
                if (evt.HasMessage || evt.Args.Count == 0)
                {
                    namedValues.Add(new NamedValue(null, evt.Message ?? string.Empty));
                }
                foreach (var arg in evt.Args)
                {
                    namedValues.Add(new NamedValue(arg.Name, arg.ValueCase switch
                    {
                        AndroidLogPacket.Types.LogEvent.Types.Arg.ValueOneofCase.IntValue => arg.IntValue.ToString(CultureInfo.InvariantCulture),
                        AndroidLogPacket.Types.LogEvent.Types.Arg.ValueOneofCase.FloatValue => arg.FloatValue.ToString(CultureInfo.InvariantCulture),
                        AndroidLogPacket.Types.LogEvent.Types.Arg.ValueOneofCase.StringValue => arg.StringValue,
                        _ => string.Empty,
                    }));
                }
                record.NamedValues = namedValues.ToArray();

                // evt.Timestamp is more accurate than the packet timestamp. It's already in the realtime clock domain.
                AddPendingRecord(record, NameResolution.PidTid, time: evt.HasTimestamp ? ((uint)BuiltinClock.Realtime, (long)evt.Timestamp) : _currentPacketTime);
            }
        }
    }
}
