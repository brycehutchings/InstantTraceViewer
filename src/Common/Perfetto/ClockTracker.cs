using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Converts timestamps between trace-global clock domains using ClockSnapshot packets, modeled after trace_processor's
    /// ClockTracker. Conversions may take multiple hops (e.g. MONOTONIC -> BOOTTIME -> REALTIME) when no single snapshot
    /// contains both clocks. Sequence-scoped clocks (ids 64-127) are handled by <see cref="PacketSequenceState"/>.
    /// All timestamps here are in nanoseconds (clock values are multiplied by the clock's unit_multiplier_ns).
    /// </summary>
    internal class ClockTracker
    {
        public const uint FirstSequenceScopedClockId = 64;
        public const uint LastSequenceScopedClockId = 127;

        public static bool IsSequenceScoped(uint clockId) => clockId >= FirstSequenceScopedClockId && clockId <= LastSequenceScopedClockId;

        // For each ordered clock pair (from, to): snapshot samples sorted by the "from" timestamp.
        private readonly Dictionary<(uint From, uint To), List<(long From, long To)>> _pairSamples = new();
        private readonly Dictionary<uint, HashSet<uint>> _edges = new();
        private readonly Dictionary<uint, long> _unitMultipliersNs = new();
        private readonly Dictionary<(uint From, uint To), uint[]> _pathCache = new();

        public void AddSnapshot(ClockSnapshot snapshot)
        {
            var clocks = new List<(uint Id, long Ns)>();
            foreach (var clock in snapshot.Clocks)
            {
                if (!clock.HasClockId || !clock.HasTimestamp || IsSequenceScoped(clock.ClockId))
                {
                    continue;
                }

                long multiplier = clock.UnitMultiplierNs == 0 ? 1 : (long)clock.UnitMultiplierNs;
                _unitMultipliersNs[clock.ClockId] = multiplier;
                clocks.Add((clock.ClockId, (long)clock.Timestamp * multiplier));
            }

            foreach (var from in clocks)
            {
                foreach (var to in clocks)
                {
                    if (from.Id == to.Id)
                    {
                        continue;
                    }

                    if (!_pairSamples.TryGetValue((from.Id, to.Id), out var samples))
                    {
                        samples = new List<(long, long)>();
                        _pairSamples.Add((from.Id, to.Id), samples);
                        GetEdges(from.Id).Add(to.Id);
                        _pathCache.Clear();
                    }

                    // Snapshots normally arrive in order, so this is almost always an append.
                    int index = UpperBound(samples, from.Ns);
                    samples.Insert(index, (from.Ns, to.Ns));
                }
            }
        }

        /// <summary>
        /// Converts a raw clock value (in the clock's units) to nanoseconds.
        /// </summary>
        public long ToNanoseconds(uint clockId, long rawTimestamp)
            => _unitMultipliersNs.TryGetValue(clockId, out long multiplier) ? rawTimestamp * multiplier : rawTimestamp;

        public bool TryConvert(uint fromClockId, long timestampNs, uint toClockId, out long result)
        {
            result = timestampNs;
            if (fromClockId == toClockId)
            {
                return true;
            }

            uint[] path = FindPath(fromClockId, toClockId);
            if (path == null)
            {
                return false;
            }

            for (int i = 0; i + 1 < path.Length; i++)
            {
                var samples = _pairSamples[(path[i], path[i + 1])];

                // Like trace_processor, use the latest snapshot at or before the timestamp, or the first snapshot.
                int index = Math.Max(0, UpperBound(samples, result) - 1);
                result += samples[index].To - samples[index].From;
            }

            return true;
        }

        /// <summary>
        /// Converts a timestamp to a UTC DateTime. If the trace has no way to reach the realtime clock, boottime (or the raw
        /// value) is shown as an offset from the Unix epoch so ordering is preserved.
        /// </summary>
        public DateTime ToDateTime(uint clockId, long timestampNs)
        {
            if (TryConvert(clockId, timestampNs, (uint)BuiltinClock.Realtime, out long realtime))
            {
                return RealtimeToDateTime(realtime);
            }

            if (TryConvert(clockId, timestampNs, (uint)BuiltinClock.Boottime, out long boottime))
            {
                return RealtimeToDateTime(boottime);
            }

            return RealtimeToDateTime(timestampNs);
        }

        public static DateTime RealtimeToDateTime(long timestampNs)
        {
            long ticks = timestampNs / 100;
            long maxTicks = DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks;
            return DateTime.UnixEpoch.AddTicks(Math.Clamp(ticks, -DateTime.UnixEpoch.Ticks, maxTicks));
        }

        private HashSet<uint> GetEdges(uint clockId)
        {
            if (!_edges.TryGetValue(clockId, out var edges))
            {
                edges = new HashSet<uint>();
                _edges.Add(clockId, edges);
            }
            return edges;
        }

        // Breadth-first search for the shortest conversion path.
        private uint[] FindPath(uint fromClockId, uint toClockId)
        {
            if (_pathCache.TryGetValue((fromClockId, toClockId), out uint[] cachedPath))
            {
                return cachedPath;
            }

            var previous = new Dictionary<uint, uint> { [fromClockId] = fromClockId };
            var queue = new Queue<uint>();
            queue.Enqueue(fromClockId);
            uint[] path = null;
            while (queue.Count > 0)
            {
                uint clock = queue.Dequeue();
                if (clock == toClockId)
                {
                    var reversed = new List<uint> { clock };
                    while (clock != fromClockId)
                    {
                        clock = previous[clock];
                        reversed.Add(clock);
                    }
                    reversed.Reverse();
                    path = reversed.ToArray();
                    break;
                }

                if (_edges.TryGetValue(clock, out var edges))
                {
                    foreach (uint next in edges)
                    {
                        if (previous.TryAdd(next, clock))
                        {
                            queue.Enqueue(next);
                        }
                    }
                }
            }

            _pathCache[(fromClockId, toClockId)] = path;
            return path;
        }

        // Index of the first sample with From > timestamp.
        private static int UpperBound(List<(long From, long To)> samples, long timestamp)
        {
            int low = 0, high = samples.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (samples[mid].From <= timestamp) low = mid + 1; else high = mid;
            }
            return low;
        }
    }
}
