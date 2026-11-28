using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Resolves a packet's timestamp into a non-sequence-scoped clock domain. Packets must be given in arrival order.
    /// Perfetto SDK producers commonly use a sequence-scoped incremental clock (via TracePacketDefaults) where each
    /// packet's timestamp is a delta from the previous packet on the same sequence, anchored by a ClockSnapshot packet
    /// emitted on that sequence.
    /// </summary>
    internal class PacketTimestampResolver
    {
        private const uint FirstSequenceScopedClockId = 64;
        private const uint LastSequenceScopedClockId = 127;
        private const uint SeqIncrementalStateCleared = 1; // TracePacket.SequenceFlags.SEQ_INCREMENTAL_STATE_CLEARED

        private sealed class SequenceClock
        {
            public bool IsIncremental;
            public ulong UnitMultiplierNs;
            public ulong SnapshotValueNs;
            public ulong LastValueNs;
            public BuiltinClock ReferenceClock;
            public ulong ReferenceTimestamp;
        }

        private sealed class SequenceState
        {
            public uint? DefaultTimestampClockId;
            public readonly Dictionary<uint, SequenceClock> Clocks = new();
        }

        // Key is TrustedPacketSequenceId
        private readonly Dictionary<uint, SequenceState> _sequenceStates = new();

        /// <summary>
        /// Returns null if the packet has no timestamp or its timestamp can't be resolved.
        /// </summary>
        public (BuiltinClock Clock, ulong Timestamp)? ProcessPacket(TracePacket packet)
        {
            _sequenceStates.TryGetValue(packet.TrustedPacketSequenceId, out SequenceState state);

            // Packet defaults and sequence-scoped clocks are part of a sequence's incremental state.
            bool incrementalStateCleared = packet.IncrementalStateCleared || (packet.SequenceFlags & SeqIncrementalStateCleared) != 0;
            if (state != null && incrementalStateCleared)
            {
                state.DefaultTimestampClockId = null;
                state.Clocks.Clear();
            }
            else if (state != null && packet.PreviousPacketDropped)
            {
                // Lost packets may have carried deltas of incremental clocks, so those clocks can't be trusted until the
                // producer clears its incremental state and emits a new clock snapshot (like trace_processor's OnPacketLoss).
                state.Clocks.Clear();
            }

            if (packet.TracePacketDefaults != null)
            {
                state ??= GetOrAddSequenceState(packet.TrustedPacketSequenceId);
                state.DefaultTimestampClockId = packet.TracePacketDefaults.HasTimestampClockId ? packet.TracePacketDefaults.TimestampClockId : null;
            }

            if (packet.ClockSnapshot != null)
            {
                ProcessClockSnapshot(packet, ref state);
            }

            if (!packet.HasTimestamp)
            {
                return null;
            }

            uint clockId = packet.HasTimestampClockId ? packet.TimestampClockId : state?.DefaultTimestampClockId ?? (uint)BuiltinClock.Boottime;
            if (clockId < FirstSequenceScopedClockId || clockId > LastSequenceScopedClockId)
            {
                return ((BuiltinClock)clockId, packet.Timestamp);
            }

            if (state == null || !state.Clocks.TryGetValue(clockId, out SequenceClock clock))
            {
                return null; // The clock snapshot defining this clock was lost (e.g. overwritten in a ring buffer).
            }

            ulong valueNs = packet.Timestamp * clock.UnitMultiplierNs;
            if (clock.IsIncremental)
            {
                clock.LastValueNs += valueNs;
                valueNs = clock.LastValueNs;
            }

            return (clock.ReferenceClock, (ulong)((long)clock.ReferenceTimestamp + ((long)valueNs - (long)clock.SnapshotValueNs)));
        }

        private void ProcessClockSnapshot(TracePacket packet, ref SequenceState state)
        {
            // Sequence-scoped clocks are anchored to a global clock in the same snapshot, preferably boottime.
            var referenceClock =
                packet.ClockSnapshot.Clocks.FirstOrDefault(c => c.HasTimestamp && c.ClockId == (uint)BuiltinClock.Boottime) ??
                packet.ClockSnapshot.Clocks.FirstOrDefault(c => c.HasTimestamp && c.ClockId < FirstSequenceScopedClockId);
            if (referenceClock == null)
            {
                return;
            }

            foreach (var clock in packet.ClockSnapshot.Clocks)
            {
                if (clock.HasTimestamp && clock.ClockId >= FirstSequenceScopedClockId && clock.ClockId <= LastSequenceScopedClockId)
                {
                    state ??= GetOrAddSequenceState(packet.TrustedPacketSequenceId);
                    ulong unitMultiplierNs = clock.UnitMultiplierNs == 0 ? 1 : clock.UnitMultiplierNs;
                    state.Clocks[clock.ClockId] = new SequenceClock
                    {
                        IsIncremental = clock.IsIncremental,
                        UnitMultiplierNs = unitMultiplierNs,
                        SnapshotValueNs = clock.Timestamp * unitMultiplierNs,
                        LastValueNs = clock.Timestamp * unitMultiplierNs,
                        ReferenceClock = (BuiltinClock)referenceClock.ClockId,
                        ReferenceTimestamp = referenceClock.Timestamp,
                    };
                }
            }
        }

        private SequenceState GetOrAddSequenceState(uint trustedPacketSequenceId)
        {
            if (!_sequenceStates.TryGetValue(trustedPacketSequenceId, out SequenceState state))
            {
                state = new SequenceState();
                _sequenceStates.Add(trustedPacketSequenceId, state);
            }
            return state;
        }
    }
}
