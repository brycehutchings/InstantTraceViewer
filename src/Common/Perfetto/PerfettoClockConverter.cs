using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    internal class PerfettoClockConverter
    {
        // Snapshot timestamp pairs for a (from, to) clock pair, sorted by the "from" timestamp.
        private sealed class ClockPairSnapshots
        {
            public readonly List<(ulong FromTimestamp, ulong ToTimestamp, int SnapshotIndex)> Entries = new();
            public int ProcessedSnapshotCount;
        }

        private readonly List<ClockSnapshot> _clockSnapshots = new();
        private readonly Dictionary<(int From, int To), ClockPairSnapshots> _clockPairSnapshots = new();
        private ulong? _earliestBootTimestamp;

        // ui.perfetto.dev appears to use the earliest timestamp as time 0 so match that behavior here. This is in BuiltinClock.Boottime domain.
        public ulong EarliestBootTimestamp => _earliestBootTimestamp ?? 0;

        public void ProcessPacket(TracePacket packet)
        {
            if (packet.ClockSnapshot != null)
            {
                _clockSnapshots.Add(packet.ClockSnapshot);
            }

            if (packet.HasTimestamp && (packet.TimestampClockId == (int)BuiltinClock.Boottime || packet.TimestampClockId == 0 /* 0 indicates default which is boottime */))
            {
                if (!_earliestBootTimestamp.HasValue || packet.Timestamp < _earliestBootTimestamp.Value)
                {
                    _earliestBootTimestamp = packet.Timestamp;
                }
            }
        }

        public ulong ConvertTimestamp(BuiltinClock fromClockId, BuiltinClock toClockId, ulong fromTimestamp)
        {
            ClockPairSnapshots pairSnapshots = GetClockPairSnapshots((int)fromClockId, (int)toClockId);
            var entries = pairSnapshots.Entries;
            if (entries.Count == 0)
            {
                // What to do here?
                System.Diagnostics.Debug.Fail("No matching clock snapshot");
                return 0;
            }

            // Find the snapshot with the closest "from" clock timestamp. Ties go to the earliest snapshot in the trace.
            int index = LowerBound(entries, fromTimestamp);
            int closest = -1;
            ulong closestDistance = 0;
            for (int candidate = index - 1; candidate <= index; candidate++)
            {
                if (candidate < 0 || candidate >= entries.Count)
                {
                    continue;
                }

                ulong distance = entries[candidate].FromTimestamp > fromTimestamp ? entries[candidate].FromTimestamp - fromTimestamp : fromTimestamp - entries[candidate].FromTimestamp;
                if (closest == -1 || distance < closestDistance || (distance == closestDistance && entries[candidate].SnapshotIndex < entries[closest].SnapshotIndex))
                {
                    closest = candidate;
                    closestDistance = distance;
                }
            }

            // Convert from "from" to "to".
            // TODO: Technically a user-defined clock may specify "UnitMultiplierNs" (0 when not set).
            return (ulong)((long)fromTimestamp + ((long)entries[closest].ToTimestamp - (long)entries[closest].FromTimestamp));
        }

        public DateTime ToRealtimeDateTime(BuiltinClock fromClock, ulong timestamp)
            => RealTimeClockToDateTime(fromClock == BuiltinClock.Realtime ? timestamp : ConvertTimestamp(fromClock, BuiltinClock.Realtime, timestamp));

        // Some packets like SystemInfo and TraceConfig do not have a timestamp so they will show at the top with the earliest timestamp.
        public DateTime GetEarliestRealtimeDateTime()
            => ToRealtimeDateTime(BuiltinClock.Boottime, EarliestBootTimestamp);

        public static DateTime RealTimeClockToDateTime(ulong timestamp)
        {
            var unixTime = (long)(timestamp / 1000000000);
            var unixTimeFraction = (long)(timestamp % 1000000000); // Fraction of a second in nanoseconds.
            return DateTime.UnixEpoch + TimeSpan.FromTicks(unixTime * TimeSpan.TicksPerSecond) + TimeSpan.FromTicks(unixTimeFraction / 100);
        }

        private ClockPairSnapshots GetClockPairSnapshots(int fromClockId, int toClockId)
        {
            if (!_clockPairSnapshots.TryGetValue((fromClockId, toClockId), out ClockPairSnapshots pairSnapshots))
            {
                pairSnapshots = new ClockPairSnapshots();
                _clockPairSnapshots.Add((fromClockId, toClockId), pairSnapshots);
            }

            // Incorporate any snapshots that arrived since this clock pair was last used.
            for (; pairSnapshots.ProcessedSnapshotCount < _clockSnapshots.Count; pairSnapshots.ProcessedSnapshotCount++)
            {
                int snapshotIndex = pairSnapshots.ProcessedSnapshotCount;
                ulong? fromTimestamp = null, toTimestamp = null;
                foreach (var clock in _clockSnapshots[snapshotIndex].Clocks)
                {
                    if (clock.HasClockId && clock.HasTimestamp)
                    {
                        if (clock.ClockId == fromClockId) fromTimestamp = clock.Timestamp;
                        if (clock.ClockId == toClockId) toTimestamp = clock.Timestamp;
                    }
                }

                if (fromTimestamp.HasValue && toTimestamp.HasValue)
                {
                    // Snapshots normally arrive in order, so this is almost always an append.
                    int insertIndex = UpperBound(pairSnapshots.Entries, fromTimestamp.Value);
                    pairSnapshots.Entries.Insert(insertIndex, (fromTimestamp.Value, toTimestamp.Value, snapshotIndex));
                }
            }

            return pairSnapshots;
        }

        // Index of the first entry with FromTimestamp >= timestamp.
        private static int LowerBound(List<(ulong FromTimestamp, ulong ToTimestamp, int SnapshotIndex)> entries, ulong timestamp)
        {
            int low = 0, high = entries.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (entries[mid].FromTimestamp < timestamp) low = mid + 1; else high = mid;
            }
            return low;
        }

        // Index of the first entry with FromTimestamp > timestamp.
        private static int UpperBound(List<(ulong FromTimestamp, ulong ToTimestamp, int SnapshotIndex)> entries, ulong timestamp)
        {
            int low = 0, high = entries.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (entries[mid].FromTimestamp <= timestamp) low = mid + 1; else high = mid;
            }
            return low;
        }
    }
}
