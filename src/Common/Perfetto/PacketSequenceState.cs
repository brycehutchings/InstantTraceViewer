using System.Text;
using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Incremental state of a packet sequence (one TraceWriter, identified by trusted_packet_sequence_id), modeled after
    /// trace_processor's PacketSequenceState: packet defaults, interned data, sequence-scoped clocks and incremental counter
    /// values. This state is reset when the producer clears it and becomes invalid when packets are lost, in which case
    /// packets that depend on it are skipped until it is cleared again.
    /// </summary>
    internal sealed class PacketSequenceState
    {
        private sealed class SequenceClock
        {
            public bool IsIncremental;
            public long UnitMultiplierNs;
            public long SnapshotValueNs;
            public long LastValueNs;
            public uint ReferenceClockId;
            public long ReferenceTimestampNs;
        }

        private readonly Dictionary<ulong, string> _eventNames = new();
        private readonly Dictionary<ulong, string> _eventCategories = new();
        private readonly Dictionary<ulong, string> _debugAnnotationNames = new();
        private readonly Dictionary<ulong, string> _debugAnnotationStringValues = new();
        private readonly Dictionary<ulong, string> _debugAnnotationValueTypeNames = new();
        private readonly Dictionary<ulong, string> _logMessageBodies = new();
        private readonly Dictionary<ulong, SourceLocation> _sourceLocations = new();
        private readonly Dictionary<uint, SequenceClock> _clocks = new();
        private readonly Dictionary<ulong, double> _incrementalCounterValues = new();

        public TracePacketDefaults Defaults { get; private set; }

        // Like trace_processor, a sequence's incremental state is invalid until the producer first clears it, since packets
        // at the start of the sequence may have been lost (e.g. overwritten in a ring buffer).
        public bool IsIncrementalStateValid { get; private set; }

        // Deprecated ThreadDescriptor packet (pre-TrackDescriptor producers). Events without a track belong to this thread and
        // TrackEvent.timestamp_delta_us values are relative to the reference timestamp.
        public ThreadDescriptor LegacyThreadDescriptor { get; private set; }
        private long _legacyTimestampNs;

        public void OnIncrementalStateCleared()
        {
            Defaults = null;
            _eventNames.Clear();
            _eventCategories.Clear();
            _debugAnnotationNames.Clear();
            _debugAnnotationStringValues.Clear();
            _debugAnnotationValueTypeNames.Clear();
            _logMessageBodies.Clear();
            _sourceLocations.Clear();
            _clocks.Clear();
            _incrementalCounterValues.Clear();
            IsIncrementalStateValid = true;
        }

        public void OnPacketLoss()
        {
            // Lost packets may have carried interned data, defaults or clock deltas.
            _clocks.Clear();
            IsIncrementalStateValid = false;
        }

        public void SetDefaults(TracePacketDefaults defaults) => Defaults = defaults;

        public void SetLegacyThreadDescriptor(ThreadDescriptor threadDescriptor)
        {
            LegacyThreadDescriptor = threadDescriptor;
            _legacyTimestampNs = threadDescriptor.ReferenceTimestampUs * 1000;
        }

        public void AddInternedData(InternedData internedData)
        {
            foreach (var entry in internedData.EventNames)
            {
                _eventNames[entry.Iid] = entry.Name;
            }
            foreach (var entry in internedData.EventCategories)
            {
                _eventCategories[entry.Iid] = entry.Name;
            }
            foreach (var entry in internedData.DebugAnnotationNames)
            {
                _debugAnnotationNames[entry.Iid] = entry.Name;
            }
            foreach (var entry in internedData.DebugAnnotationStringValues)
            {
                _debugAnnotationStringValues[entry.Iid] = Encoding.UTF8.GetString(entry.Str.Span);
            }
            foreach (var entry in internedData.DebugAnnotationValueTypeNames)
            {
                _debugAnnotationValueTypeNames[entry.Iid] = entry.Name;
            }
            foreach (var entry in internedData.LogMessageBody)
            {
                _logMessageBodies[entry.Iid] = entry.Body;
            }
            foreach (var entry in internedData.SourceLocations)
            {
                _sourceLocations[entry.Iid] = entry;
            }
        }

        public string GetEventName(ulong iid) => Lookup(_eventNames, iid, "NameIid");
        public string GetEventCategory(ulong iid) => _eventCategories.TryGetValue(iid, out string category) ? category : $"unknown({iid})";
        public string GetDebugAnnotationName(ulong iid) => Lookup(_debugAnnotationNames, iid, "DebugAnnotationNameIid");
        public string GetDebugAnnotationStringValue(ulong iid) => Lookup(_debugAnnotationStringValues, iid, "DebugAnnotationStringValueIid");
        public string GetDebugAnnotationValueTypeName(ulong iid) => Lookup(_debugAnnotationValueTypeNames, iid, "DebugAnnotationValueTypeNameIid");
        public string GetLogMessageBody(ulong iid) => Lookup(_logMessageBodies, iid, "LogMessageBodyIid");
        public SourceLocation GetSourceLocation(ulong iid) => _sourceLocations.GetValueOrDefault(iid);

        private static string Lookup(Dictionary<ulong, string> interned, ulong iid, string kind)
            => interned.TryGetValue(iid, out string value) ? value : $"Unknown {kind}={iid}";

        /// <summary>
        /// Applies a counter value for an incremental counter track: the value is a delta from the previous value on this
        /// sequence, and resets to 0 when incremental state is cleared.
        /// </summary>
        public double AccumulateIncrementalCounter(ulong trackUuid, double delta)
        {
            double value = _incrementalCounterValues.GetValueOrDefault(trackUuid) + delta;
            _incrementalCounterValues[trackUuid] = value;
            return value;
        }

        /// <summary>
        /// Registers sequence-scoped clocks defined by a clock snapshot emitted on this sequence.
        /// </summary>
        public void AddClockSnapshot(ClockSnapshot snapshot, ClockTracker clockTracker)
        {
            // Sequence-scoped clocks are anchored to a global clock in the same snapshot, preferably boottime.
            var referenceClock =
                snapshot.Clocks.FirstOrDefault(c => c.HasTimestamp && c.ClockId == (uint)BuiltinClock.Boottime) ??
                snapshot.Clocks.FirstOrDefault(c => c.HasTimestamp && !ClockTracker.IsSequenceScoped(c.ClockId));
            if (referenceClock == null)
            {
                return;
            }

            long referenceTimestampNs = clockTracker.ToNanoseconds(referenceClock.ClockId, (long)referenceClock.Timestamp);
            foreach (var clock in snapshot.Clocks)
            {
                if (clock.HasTimestamp && ClockTracker.IsSequenceScoped(clock.ClockId))
                {
                    long unitMultiplierNs = clock.UnitMultiplierNs == 0 ? 1 : (long)clock.UnitMultiplierNs;
                    _clocks[clock.ClockId] = new SequenceClock
                    {
                        IsIncremental = clock.IsIncremental,
                        UnitMultiplierNs = unitMultiplierNs,
                        SnapshotValueNs = (long)clock.Timestamp * unitMultiplierNs,
                        LastValueNs = (long)clock.Timestamp * unitMultiplierNs,
                        ReferenceClockId = referenceClock.ClockId,
                        ReferenceTimestampNs = referenceTimestampNs,
                    };
                }
            }
        }

        /// <summary>
        /// Resolves the packet's timestamp into a trace-global clock domain, in nanoseconds. Returns null if the packet has no
        /// timestamp or it can't be resolved. Must be called for every packet in arrival order since incremental clocks
        /// accumulate deltas.
        /// </summary>
        public (uint ClockId, long TimestampNs)? ResolveTimestamp(TracePacket packet, ClockTracker clockTracker)
        {
            if (!packet.HasTimestamp)
            {
                return ResolveLegacyTrackEventTimestamp(packet.TrackEvent);
            }

            uint clockId = packet.HasTimestampClockId ? packet.TimestampClockId
                : Defaults?.HasTimestampClockId == true ? Defaults.TimestampClockId
                : (uint)BuiltinClock.Boottime;
            if (!ClockTracker.IsSequenceScoped(clockId))
            {
                return (clockId, clockTracker.ToNanoseconds(clockId, (long)packet.Timestamp));
            }

            if (!_clocks.TryGetValue(clockId, out SequenceClock clock))
            {
                return null; // The clock snapshot defining this clock was lost (e.g. overwritten in a ring buffer).
            }

            long valueNs = (long)packet.Timestamp * clock.UnitMultiplierNs;
            if (clock.IsIncremental)
            {
                clock.LastValueNs += valueNs;
                valueNs = clock.LastValueNs;
            }

            return (clock.ReferenceClockId, clock.ReferenceTimestampNs + (valueNs - clock.SnapshotValueNs));
        }

        // Deprecated TrackEvent timestamps are in microseconds of CLOCK_MONOTONIC.
        private (uint ClockId, long TimestampNs)? ResolveLegacyTrackEventTimestamp(TrackEvent trackEvent)
        {
            switch (trackEvent?.TimestampCase)
            {
                case TrackEvent.TimestampOneofCase.TimestampDeltaUs:
                    _legacyTimestampNs += trackEvent.TimestampDeltaUs * 1000;
                    return ((uint)BuiltinClock.Monotonic, _legacyTimestampNs);
                case TrackEvent.TimestampOneofCase.TimestampAbsoluteUs:
                    return ((uint)BuiltinClock.Monotonic, trackEvent.TimestampAbsoluteUs * 1000);
                default:
                    return null;
            }
        }
    }
}
