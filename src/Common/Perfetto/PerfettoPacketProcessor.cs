using Google.Protobuf;
using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Converts Perfetto trace packets into <see cref="PerfettoRecord"/>s.
    /// Packets must be given in arrival order (the order they appear in the trace) because interned data and slice
    /// begin/end matching are tracked per packet sequence. Records are held until taken, at which point timestamps are
    /// converted, process/thread names are resolved and the records are sorted by timestamp.
    /// </summary>
    public class PerfettoPacketProcessor
    {
        private static readonly JsonFormatter JsonFormatter = new JsonFormatter(JsonFormatter.Settings.Default.WithIndentation());

        private enum TimestampKind
        {
            Earliest, // Packet has no timestamp.
            Clock,
        }

        private enum NameResolution
        {
            None,
            Track, // Resolve process/thread from the track uuid or packet sequence.
            PidTid, // Resolve process/thread names from the record's pid/tid.
        }

        private struct PendingRecord
        {
            public PerfettoRecord Record;
            public TimestampKind TimestampKind;
            public BuiltinClock Clock;
            public ulong RawTimestamp;
            public NameResolution NameResolution;
            public ulong? TrackUuid;
            public uint TrustedPacketSequenceId;
        }

        private readonly InternedStringManager _internedStringManager = new();
        private readonly ProcessThreadTracker _processThreadTracker = new();
        private readonly PerfettoClockConverter _clockConverter = new();
        private readonly PacketTimestampResolver _timestampResolver = new();
        private readonly Dictionary<uint, Stack<string>> _sliceBeginNames = new();

        // The resolved timestamp of the packet currently being processed.
        private (BuiltinClock Clock, ulong Timestamp)? _currentPacketTimestamp;

        private List<PendingRecord> _pendingRecords = new();
        private List<FtraceEvent> _pendingFtracePrints = new();

        // Incremental release state. Positions are counts of the pending lists above (records, ftrace prints).
        // See TraceSorter in Perfetto's trace_processor: once at least two flushes have completed since the last release,
        // a "read buffers completed" service event makes everything that arrived before the previous release point final.
        private (int Records, int FtracePrints) _releaseCandidatePosition;
        private (int Records, int FtracePrints) _releasedPosition;
        private int _flushesSinceRelease;
        private DateTime _latestTakenTimestamp = DateTime.MinValue;

        // See ParseSystraceTracePoint in Perfetto's trace_processor for the known structure of the 'Buf' field.
        private readonly Dictionary<(uint pid, int tid), Stack<string>> _ftracePrintStacks = new();

        // In rare cases an FTrace end packet won't specify the pid so we have to look it up by last observed tid from a begin packet...
        private readonly Dictionary<int /* tid */, int /* pid */> _ftraceBeginPidTracker = new();

        /// <summary>
        /// True once a "read buffers completed" service event has been seen, meaning incremental release is possible.
        /// </summary>
        public bool HasSeenReadBuffersCompleted { get; private set; }

        /// <summary>
        /// The number of taken records whose timestamp was older than a record taken in an earlier call.
        /// </summary>
        public int LateRecordCount { get; private set; }

        public void ProcessPacket(TracePacket packet)
        {
            _processThreadTracker.ProcessPacket(packet);
            _clockConverter.ProcessPacket(packet);

            _currentPacketTimestamp = _timestampResolver.ProcessPacket(packet);
            if (_currentPacketTimestamp is { Clock: BuiltinClock.Boottime } bootTimestamp)
            {
                _clockConverter.ObserveBootTimestamp(bootTimestamp.Timestamp);
            }

            // Interned strings may be reset or overridden and so the interned string manager can't be precomputed.
            // It must be used as it is consuming packets.
            _internedStringManager.ProcessPacket(packet);

            if (packet.ServiceEvent != null)
            {
                ProcessServiceEvent(packet.ServiceEvent);
            }
            else if (packet.SystemInfo != null)
            {
                AddMetadataRecord(packet, "SystemInfo", JsonFormatter.Format(packet.SystemInfo));
            }
            else if (packet.TraceConfig != null)
            {
                AddMetadataRecord(packet, "TraceConfig", JsonFormatter.Format(packet.TraceConfig));
            }
            else if (packet.ProcessTree != null)
            {
                // Handled by the ProcessThreadTracker
            }
            else if (packet.TrackEvent != null)
            {
                ProcessTrackEvent(packet);
            }
            else if (packet.AndroidLog != null)
            {
                ParseAndroidLogEvent(packet);
            }
            else if (packet.FtraceEvents != null)
            {
                // FTrace events may be out of order so they must be sorted before the Begin/End print messages can be matched.
                foreach (var e in packet.FtraceEvents.Event)
                {
                    if (e.EventCase == FtraceEvent.EventOneofCase.Print && e.Print.HasBuf && e.HasPid && e.HasTimestamp)
                    {
                        _pendingFtracePrints.Add(e);
                    }
                }
            }
            else if (packet.PerfSample != null)
            {
                // Stack sampling ignored. Too noisy and not intended for a log viewer.
            }
        }

        /// <summary>
        /// Returns all pending records sorted by timestamp.
        /// </summary>
        public List<PerfettoRecord> TakeRecords(CancellationToken cancellationToken = default)
        {
            _flushesSinceRelease = 0;
            return TakeRecords((_pendingRecords.Count, _pendingFtracePrints.Count), cancellationToken);
        }

        /// <summary>
        /// Returns the pending records which Perfetto's service events indicate can no longer be preceded by records
        /// yet to arrive, sorted by timestamp. Returns an empty list if none are ready.
        /// </summary>
        public List<PerfettoRecord> TakeReadyRecords(CancellationToken cancellationToken = default)
            => _releasedPosition == (0, 0) ? new List<PerfettoRecord>() : TakeRecords(_releasedPosition, cancellationToken);

        private void ProcessServiceEvent(TracingServiceEvent serviceEvent)
        {
            if (serviceEvent.AllDataSourcesFlushed)
            {
                _flushesSinceRelease++;
            }
            else if (serviceEvent.ReadTracingBuffersCompleted)
            {
                HasSeenReadBuffersCompleted = true;
                if (_flushesSinceRelease >= 2)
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
            List<FtraceEvent> pendingFtracePrints = _pendingFtracePrints.GetRange(0, position.FtracePrints);
            _pendingRecords.RemoveRange(0, position.Records);
            _pendingFtracePrints.RemoveRange(0, position.FtracePrints);

            static (int, int) Subtract((int Records, int FtracePrints) a, (int Records, int FtracePrints) b)
                => (Math.Max(0, a.Records - b.Records), Math.Max(0, a.FtracePrints - b.FtracePrints));
            _releasedPosition = Subtract(_releasedPosition, position);
            _releaseCandidatePosition = Subtract(_releaseCandidatePosition, position);

            ProcessFtracePrints(pendingRecords, pendingFtracePrints, cancellationToken);

            var records = new PerfettoRecord[pendingRecords.Count];
            for (int i = 0; i < pendingRecords.Count; i++)
            {
                records[i] = ResolvePendingRecord(pendingRecords[i]);
                if (records[i].Timestamp < _latestTakenTimestamp)
                {
                    LateRecordCount++;
                }
            }

            // Stable sort so that records with equal timestamps stay in arrival order.
            List<PerfettoRecord> sortedRecords = records.OrderBy(r => r.Timestamp).ToList();
            if (sortedRecords.Count > 0 && sortedRecords[^1].Timestamp > _latestTakenTimestamp)
            {
                _latestTakenTimestamp = sortedRecords[^1].Timestamp;
            }

            return sortedRecords;
        }

        private PerfettoRecord ResolvePendingRecord(in PendingRecord pendingRecord)
        {
            PerfettoRecord record = pendingRecord.Record;
            record.Timestamp = pendingRecord.TimestampKind == TimestampKind.Earliest
                ? _clockConverter.GetEarliestRealtimeDateTime()
                : _clockConverter.ToRealtimeDateTime(pendingRecord.Clock, pendingRecord.RawTimestamp);

            if (pendingRecord.NameResolution == NameResolution.Track)
            {
                ProcessThreadTracker.ThreadData threadData = _processThreadTracker.GetThreadData(pendingRecord.TrackUuid, pendingRecord.TrustedPacketSequenceId);
                ProcessThreadTracker.ProcessData processData = _processThreadTracker.GetProcessData(pendingRecord.TrackUuid, pendingRecord.TrustedPacketSequenceId, threadData);
                record.ProcessName = processData?.Name;
                record.ThreadName = threadData?.Name;
                record.Pid = processData?.Pid ?? threadData?.Pid ?? 0;
                record.Tid = threadData?.Tid ?? 0;
            }
            else if (pendingRecord.NameResolution == NameResolution.PidTid)
            {
                record.ProcessName = _processThreadTracker.GetProcessDataByPid(record.Pid)?.Name;
                record.ThreadName = _processThreadTracker.GetThreadDataByTid(record.Tid)?.Name;
            }

            return record;
        }

        private PendingRecord CreatePacketPendingRecord(TracePacket packet, PerfettoRecord record, NameResolution nameResolution)
            => new PendingRecord
            {
                Record = record,
                TimestampKind = _currentPacketTimestamp.HasValue ? TimestampKind.Clock : TimestampKind.Earliest,
                Clock = _currentPacketTimestamp?.Clock ?? BuiltinClock.Boottime,
                RawTimestamp = _currentPacketTimestamp?.Timestamp ?? 0,
                NameResolution = nameResolution,
                TrackUuid = packet.TrackEvent?.HasTrackUuid ?? false ? packet.TrackEvent.TrackUuid : null,
                TrustedPacketSequenceId = packet.TrustedPacketSequenceId,
            };

        private void AddMetadataRecord(TracePacket packet, string name, string json)
        {
            PerfettoRecord record = new();
            record.Source = Source.Metadata;
            record.Name = name;
            record.Priority = Priority.Info;
            record.NamedValues = [new NamedValue { Name = null, Value = json }];
            _pendingRecords.Add(CreatePacketPendingRecord(packet, record, NameResolution.None));
        }

        private void ProcessFtracePrints(List<PendingRecord> pendingRecords, List<FtraceEvent> ftracePrints, CancellationToken cancellationToken)
        {
            void AddRecord(FtraceEvent evt, string name, int pid, Category category)
            {
                PerfettoRecord record = new();
                record.Source = Source.FTrace;
                record.Name = name;
                record.Pid = pid;
                record.Tid = (int)evt.Pid /* kernel pid appears to be tid... */;
                record.Category = category;
                record.Priority = Priority.Info;
                pendingRecords.Add(new PendingRecord
                {
                    Record = record,
                    TimestampKind = TimestampKind.Clock,
                    Clock = BuiltinClock.Boottime,
                    RawTimestamp = evt.Timestamp,
                    NameResolution = NameResolution.PidTid,
                });
            }

            // FTrace events may be out of order so they must be sorted first in order to process the Begin/End print messages correctly...
            foreach (var e in ftracePrints.OrderBy(e => e.Timestamp))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string buf = e.Print.Buf.TrimEnd('\n');
                if (buf.StartsWith("B|")) // Begin
                {
                    int nameIndex = buf.IndexOf('|', 2);
                    if (nameIndex != -1 && nameIndex < buf.Length - 1 && int.TryParse(buf[2..nameIndex], out int pid))
                    {
                        string name = buf[(nameIndex + 1)..];

                        Stack<string> printStack;
                        if (!_ftracePrintStacks.TryGetValue((e.Pid, pid), out printStack))
                        {
                            printStack = new Stack<string>();
                            _ftracePrintStacks.Add((e.Pid, pid), printStack);
                        }

                        AddRecord(e, name, pid, Category.Begin);

                        printStack.Push(name);
                        _ftraceBeginPidTracker[(int)e.Pid /* kernel pid is tid */] = pid;
                    }
                }
                else if (buf.StartsWith("E|")) // End
                {
                    int pid;
                    if (int.TryParse(buf[2..], out pid) || _ftraceBeginPidTracker.TryGetValue((int)e.Pid, out pid))
                    {
                        // Must protect against getting an End without a matching Begin.
                        if (_ftracePrintStacks.TryGetValue((e.Pid, pid), out Stack<string> printStack) && printStack.TryPop(out string name))
                        {
                            AddRecord(e, name, pid, Category.End);
                        }
                    }
                }
                else if (buf.StartsWith("I")) // Instant
                {
                    int nameIndex = buf.IndexOf('|', 2);
                    if (nameIndex != -1 && nameIndex < buf.Length - 1 && int.TryParse(buf[2..nameIndex], out int pid))
                    {
                        string name = buf[(nameIndex + 1)..];
                        AddRecord(e, name, pid, Category.None);
                    }
                }
            }
        }

        private void ProcessTrackEvent(TracePacket packet)
        {
            // Use the provided non-interned name if available.
            string name = string.Empty;
            if (packet.TrackEvent.NameFieldCase == TrackEvent.NameFieldOneofCase.NameIid)
            {
                name = _internedStringManager.GetInternedEventName(packet, packet.TrackEvent.NameIid);
            }
            else if (packet.TrackEvent.NameFieldCase == TrackEvent.NameFieldOneofCase.Name)
            {
                name = packet.TrackEvent.Name;
            }

            // Later versions of Perfetto do not store the event name with the SliceEnd. Instead if must be inferred using a stack.
            // TODO: Handle packet.SequenceFlags & SEQ_INCREMENTAL_STATE_CLEARED?

            if (!string.IsNullOrEmpty(name) && packet.TrackEvent.Type == TrackEvent.Types.Type.SliceBegin)
            {
                Stack<string> nameStack = null;
                if (_sliceBeginNames.TryGetValue(packet.TrustedPacketSequenceId, out nameStack))
                {
                    nameStack.Push(name);
                }
                else
                {
                    nameStack = new Stack<string>(new[] { name });
                    _sliceBeginNames.Add(packet.TrustedPacketSequenceId, nameStack);
                }
            }
            else if (string.IsNullOrEmpty(name) && packet.TrackEvent.Type == TrackEvent.Types.Type.SliceEnd)
            {
                Stack<string> nameStack = null;
                if (_sliceBeginNames.TryGetValue(packet.TrustedPacketSequenceId, out nameStack) && nameStack.Count > 0)
                {
                    name = nameStack.Pop();
                }
                else
                {
                    name = "!!!MatchingSliceBeginMissing!!!";
                }
            }

            // See https://github.com/google/perfetto/blob/21753a5bd0877d6b7aac4bea0b593d3f8e55cfef/src/trace_processor/util/debug_annotation_parser.cc
            List<NamedValue> namedValues = new();
            foreach (var debugAnnotation in packet.TrackEvent.DebugAnnotations)
            {
                string debugAnnotationName = string.Empty;
                if (debugAnnotation.HasNameIid && debugAnnotation.NameFieldCase == DebugAnnotation.NameFieldOneofCase.NameIid)
                {
                    debugAnnotationName = _internedStringManager.GetInternedDebugAnnotationName(packet, debugAnnotation.NameIid);
                }
                else if (debugAnnotation.HasName)
                {
                    debugAnnotationName = debugAnnotation.Name;
                }
                else
                {
                    debugAnnotationName = "???";
                }

                var debugAnnotationValue = GetDebugAnnotationStringValue(debugAnnotation);
                namedValues.Add(new NamedValue(debugAnnotationName, debugAnnotationValue));
            }

            PerfettoRecord record = new();
            record.Name = name;
            record.Source = Source.TrackEvent;
            record.Category = packet.TrackEvent.Type switch
            {
                TrackEvent.Types.Type.SliceBegin => Category.Begin,
                TrackEvent.Types.Type.SliceEnd => Category.End,
                _ => Category.None,
            };
            record.Priority = record.Category == Category.None ? Priority.Info : Priority.Verbose;
            record.NamedValues = namedValues.ToArray();
            _pendingRecords.Add(CreatePacketPendingRecord(packet, record, NameResolution.Track));
        }

        // See DebugAnnotationParser::ParseDebugAnnotationValue
        private static string GetDebugAnnotationStringValue(DebugAnnotation debugAnnotation)
        {
            switch (debugAnnotation.ValueCase)
            {
                case DebugAnnotation.ValueOneofCase.None:
                    return string.Empty;
                case DebugAnnotation.ValueOneofCase.BoolValue:
                    return debugAnnotation.BoolValue.ToString();
                case DebugAnnotation.ValueOneofCase.UintValue:
                    return debugAnnotation.UintValue.ToString();
                case DebugAnnotation.ValueOneofCase.IntValue:
                    return debugAnnotation.IntValue.ToString();
                case DebugAnnotation.ValueOneofCase.DoubleValue:
                    return debugAnnotation.DoubleValue.ToString();
                case DebugAnnotation.ValueOneofCase.StringValue:
                    return debugAnnotation.StringValue;
                case DebugAnnotation.ValueOneofCase.PointerValue:
                    return debugAnnotation.PointerValue.ToString("X");
                case DebugAnnotation.ValueOneofCase.NestedValue:
                    // This annotation type is marked as deprecated.
                    return GetDebugAnnotationNestedValueStringValue(debugAnnotation.NestedValue);
                case DebugAnnotation.ValueOneofCase.LegacyJsonValue:
                    return debugAnnotation.LegacyJsonValue;
            }

            if ((debugAnnotation.ArrayValues?.Count ?? 0) > 0)
            {
                // TODO: Is this right? Do I just ignore the Values on this annotation? Why isn't this one of the "ValueCase"?
                return $"[{string.Join(", ", debugAnnotation.ArrayValues.Select(a => GetDebugAnnotationStringValue(a)))}]";
            }

            if (debugAnnotation.DictEntries != null)
            {
                return "<UNSUPPORTED DICTIONARY>";
                // TODO: Do I just ignore the Values on this annotation? Why isn't this one of the "ValueCase"?
                // TODO: Implement me.
            }

            return string.Empty;
        }

        private static string GetDebugAnnotationNestedValueStringValue(DebugAnnotation.Types.NestedValue nestedValue)
        {
            if (nestedValue.HasIntValue)
            {
                return nestedValue.IntValue.ToString();
            }
            else if (nestedValue.HasBoolValue)
            {
                return nestedValue.BoolValue.ToString();
            }
            else if (nestedValue.HasDoubleValue)
            {
                return nestedValue.DoubleValue.ToString();
            }
            else if (nestedValue.HasStringValue)
            {
                return nestedValue.StringValue;
            }
            // nestedValue.NestedType is unspecified when the NestedValue contains array data so it is ignored.
            else if (nestedValue.ArrayValues?.Count > 0)
            {
                return $"[{string.Join(", ", nestedValue.ArrayValues.Select(av => GetDebugAnnotationNestedValueStringValue(av)))}]";
            }
            else if (nestedValue.DictKeys?.Count > 0)
            {
                System.Diagnostics.Debug.Assert(nestedValue.DictKeys.Count == nestedValue.DictValues.Count);
                return $"[{string.Join(", ", nestedValue.DictKeys.Select((dk, i) => $"{dk}={GetDebugAnnotationNestedValueStringValue(nestedValue.DictValues[i])}"))}]";
            }

            return "UNSPECIFIED NESTED VALUE TYPE";
        }

        private void ParseAndroidLogEvent(TracePacket packet)
        {
            foreach (var evt in packet.AndroidLog.Events)
            {
                var pid = evt.HasPid ? evt.Pid : 0;
                var tid = evt.HasTid ? evt.Tid : 0;

                PerfettoRecord record = new();
                record.Name = evt.HasTag ? evt.Tag : string.Empty;
                record.Source = evt.LogId switch
                {
                    AndroidLogId.LidDefault => Source.LogcatDefault,
                    AndroidLogId.LidRadio => Source.LogcatRadio,
                    AndroidLogId.LidEvents => Source.LogcatEvents,
                    AndroidLogId.LidSystem => Source.LogcatSystem,
                    AndroidLogId.LidCrash => Source.LogcatCrash,
                    AndroidLogId.LidStats => Source.LogcatStats,
                    AndroidLogId.LidSecurity => Source.LogcatSecurity,
                    AndroidLogId.LidKernel => Source.LogcatKernel,
                    _ => throw new NotImplementedException($"Unknown AndroidLogId: {evt.LogId}"),
                };
                record.Priority = evt.Prio switch
                {
                    AndroidLogPriority.PrioVerbose => Priority.Verbose,
                    AndroidLogPriority.PrioDebug => Priority.Debug,
                    AndroidLogPriority.PrioInfo => Priority.Info,
                    AndroidLogPriority.PrioWarn => Priority.Warning,
                    AndroidLogPriority.PrioError => Priority.Error,
                    AndroidLogPriority.PrioFatal => Priority.Fatal,
                    _ => throw new NotImplementedException($"Unknown AndroidLogPriority: {evt.Prio}"),
                };
                record.Pid = pid;
                record.Tid = tid;
                record.NamedValues = [new NamedValue(null, evt.Message ?? string.Empty)];

                // evt.Timestamp is more accurate than packet.Timestamp. It's already in the Realtime clock domain.
                _pendingRecords.Add(new PendingRecord
                {
                    Record = record,
                    TimestampKind = TimestampKind.Clock,
                    Clock = BuiltinClock.Realtime,
                    RawTimestamp = evt.Timestamp,
                    NameResolution = NameResolution.PidTid,
                });
            }
        }
    }
}
