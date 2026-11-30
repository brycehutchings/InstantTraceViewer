using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Tracks TrackDescriptors and process/thread names, modeled after trace_processor's track and process trackers.
    /// Names are recorded with the time they were observed so that when a pid/tid is reused, a record gets the name that was
    /// current at the record's time.
    /// </summary>
    internal class TrackTracker
    {
        public record struct ResolvedTrack(int? Pid, int? Tid, string TrackName, CounterDescriptor Counter, bool IsThreadTrack);

        private sealed class NameEntry
        {
            public (uint ClockId, long TimestampNs)? Time;
            public DateTime? ResolvedTime;
            public int Pid;
            public string Name;
            public int? Uid; // Only for processes.

            // A new process/thread started with this id, so earlier entries describe an earlier one whose id was reused.
            public bool IsStart;
        }

        // Matches trace_processor's limit on the number of ancestors a track can have.
        private const int MaxTrackDepth = 100;

        private readonly Dictionary<ulong, TrackDescriptor> _tracks = new();
        private readonly Dictionary<int, List<NameEntry>> _processNames = new();
        private readonly Dictionary<int, List<NameEntry>> _threadNames = new();
        private readonly ClockTracker _clockTracker;

        public TrackTracker(ClockTracker clockTracker)
        {
            _clockTracker = clockTracker;
        }

        public void AddTrackDescriptor(TrackDescriptor descriptor, (uint ClockId, long TimestampNs)? time)
        {
            // Descriptors are re-emitted (e.g. after incremental state is cleared), so the latest wins.
            _tracks[descriptor.Uuid] = descriptor;

            if (descriptor.Process != null)
            {
                AddProcessDescriptor(descriptor.Process, time);
            }

            if (descriptor.Thread != null)
            {
                AddThreadDescriptor(descriptor.Thread, time);
            }
        }

        public void AddProcessDescriptor(ProcessDescriptor process, (uint ClockId, long TimestampNs)? time)
        {
            string name = !string.IsNullOrEmpty(process.ProcessName) ? process.ProcessName : process.Cmdline.FirstOrDefault();
            AddProcess(process.Pid, name, time);
        }

        public void AddThreadDescriptor(ThreadDescriptor thread, (uint ClockId, long TimestampNs)? time)
            => AddThread(thread.Tid, thread.Pid, thread.ThreadName, time);

        public void AddProcessTree(ProcessTree processTree, (uint ClockId, long TimestampNs)? time)
        {
            foreach (var process in processTree.Processes)
            {
                if (process.HasPid)
                {
                    AddProcess(process.Pid, process.Cmdline.FirstOrDefault(), time, process.HasUid ? process.Uid : null);
                }
            }

            foreach (var thread in processTree.Threads)
            {
                if (thread.HasTid)
                {
                    AddThread(thread.Tid, thread.Tgid, thread.Name, time);
                }
            }
        }

        public void AddProcess(int pid, string name, (uint ClockId, long TimestampNs)? time, int? uid = null)
        {
            if (pid > 0 && (!string.IsNullOrEmpty(name) || uid.HasValue))
            {
                AddEntry(_processNames, pid, new NameEntry { Time = time, Pid = pid, Name = string.IsNullOrEmpty(name) ? null : name, Uid = uid });
            }
        }

        public void AddThread(int tid, int pid, string name, (uint ClockId, long TimestampNs)? time)
        {
            if (tid > 0 && (pid > 0 || !string.IsNullOrEmpty(name)))
            {
                AddEntry(_threadNames, tid, new NameEntry { Time = time, Pid = pid, Name = string.IsNullOrEmpty(name) ? null : name });
            }
        }

        /// <summary>
        /// A new process was created (fork). Its main thread has the name of the thread that created it until it's renamed.
        /// </summary>
        public void StartProcess(int pid, string name, (uint ClockId, long TimestampNs) time)
        {
            AddEntry(_processNames, pid, new NameEntry { Time = time, Pid = pid, IsStart = true });
            AddEntry(_threadNames, pid, new NameEntry { Time = time, Pid = pid, Name = NullIfEmpty(name), IsStart = true });
        }

        /// <summary>
        /// A new thread was created in a process (pid 0 if unknown).
        /// </summary>
        public void StartThread(int tid, int pid, string name, (uint ClockId, long TimestampNs) time)
            => AddEntry(_threadNames, tid, new NameEntry { Time = time, Pid = pid, Name = NullIfEmpty(name), IsStart = true });

        public bool IsProcess(int pid) => _processNames.ContainsKey(pid);

        private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        private static void AddEntry(Dictionary<int, List<NameEntry>> entriesById, int id, NameEntry entry)
        {
            if (!entriesById.TryGetValue(id, out var entries))
            {
                entries = new List<NameEntry>();
                entriesById.Add(id, entries);
            }

            // Avoid unbounded growth from periodically re-emitted descriptors and process trees.
            NameEntry last = entries.Count > 0 ? entries[^1] : null;
            if (!entry.IsStart && last != null && last.Name == entry.Name &&
                (last.Pid == entry.Pid || entry.Pid == 0) && (last.Uid == entry.Uid || entry.Uid == null))
            {
                return;
            }

            entries.Add(entry);
        }

        public bool TryGetCounterDescriptor(ulong trackUuid, out CounterDescriptor counter)
        {
            counter = _tracks.GetValueOrDefault(trackUuid)?.Counter;
            return counter != null;
        }

        /// <summary>
        /// Like trace_processor, a track is invalid if one of its ancestors is unknown, its ancestors form a loop, or it is too
        /// deeply nested. An unknown track itself is valid since it is treated as a root track.
        /// </summary>
        public bool IsTrackHierarchyValid(ulong trackUuid)
        {
            var seen = new HashSet<ulong>();
            ulong uuid = trackUuid;
            for (int depth = 0; depth < MaxTrackDepth; depth++)
            {
                if (uuid == 0)
                {
                    return true;
                }

                if (!seen.Add(uuid))
                {
                    return false;
                }

                if (!_tracks.TryGetValue(uuid, out TrackDescriptor track))
                {
                    return depth == 0;
                }

                uuid = track.ParentUuid;
            }

            return false;
        }

        /// <summary>
        /// Resolves the process/thread a track belongs to by walking its parent tracks. Returns null if the track is unknown.
        /// </summary>
        public ResolvedTrack? ResolveTrack(ulong trackUuid)
        {
            if (!_tracks.TryGetValue(trackUuid, out TrackDescriptor track))
            {
                return null;
            }

            string trackName = GetTrackName(track);
            CounterDescriptor counter = track.Counter;
            bool isThreadTrack = track.Thread != null;
            int? pid = null, tid = null;
            for (int depth = 0; track != null && depth < MaxTrackDepth; depth++)
            {
                if (track.Thread != null)
                {
                    tid ??= track.Thread.Tid;
                    pid ??= track.Thread.Pid;
                }

                if (track.Process != null)
                {
                    pid ??= track.Process.Pid;
                }

                if (pid.HasValue || !track.HasParentUuid)
                {
                    break;
                }

                track = _tracks.GetValueOrDefault(track.ParentUuid);
            }

            if (tid.HasValue && (!pid.HasValue || pid == 0))
            {
                pid = GetThreadPid(tid.Value, DateTime.MaxValue);
            }

            return new ResolvedTrack(pid, tid, trackName, counter, isThreadTrack);
        }

        public static string GetTrackName(TrackDescriptor track)
            => track.StaticOrDynamicNameCase switch
            {
                TrackDescriptor.StaticOrDynamicNameOneofCase.Name => track.Name,
                TrackDescriptor.StaticOrDynamicNameOneofCase.StaticName => track.StaticName,
                TrackDescriptor.StaticOrDynamicNameOneofCase.AtraceName => track.AtraceName,
                _ => null,
            };

        // Like trace_processor, a process without a better name, like the command line from a process tree, is named after
        // its main thread, whose tid is the pid.
        public string GetProcessName(int pid, DateTime time)
            => FindEntry(_processNames, pid, time, requireName: true)?.Name ?? GetThreadName(pid, time);

        public int? GetProcessUid(int pid, DateTime time) => FindEntry(_processNames, pid, time, requireName: false, requireUid: true)?.Uid;

        public string GetThreadName(int tid, DateTime time) => FindEntry(_threadNames, tid, time, requireName: true)?.Name;

        public int? GetThreadPid(int tid, DateTime time)
        {
            int pid = FindEntry(_threadNames, tid, time, requireName: false, requirePid: true)?.Pid ?? 0;
            if (pid <= 0 && FindEntry(_processNames, tid, time, requireName: false) != null)
            {
                pid = tid; // Process trees don't always list main threads, whose tid is the pid.
            }

            return pid > 0 ? pid : null;
        }

        // Returns the latest entry observed at or before the time, or else the earliest entry (e.g. a process tree scanned
        // shortly after the trace started describes processes that were already running). Only entries for the same
        // process/thread are considered, i.e. between the starts (from kernel events) around the time, if pids were reused.
        private NameEntry FindEntry(Dictionary<int, List<NameEntry>> entriesById, int id, DateTime time, bool requireName, bool requirePid = false, bool requireUid = false)
        {
            if (!entriesById.TryGetValue(id, out var entries))
            {
                return null;
            }

            DateTime lifetimeStart = DateTime.MinValue, lifetimeEnd = DateTime.MaxValue;
            foreach (var entry in entries)
            {
                if (entry.IsStart)
                {
                    DateTime startTime = GetEntryTime(entry);
                    if (startTime <= time && startTime > lifetimeStart)
                    {
                        lifetimeStart = startTime;
                    }
                    else if (startTime > time && startTime < lifetimeEnd)
                    {
                        lifetimeEnd = startTime;
                    }
                }
            }

            NameEntry best = null, earliest = null;
            foreach (var entry in entries)
            {
                if ((requireName && entry.Name == null) || (requirePid && entry.Pid <= 0) || (requireUid && entry.Uid == null))
                {
                    continue;
                }

                DateTime entryTime = GetEntryTime(entry);
                if (entryTime < lifetimeStart || entryTime >= lifetimeEnd)
                {
                    continue;
                }

                if (entryTime <= time && (best == null || entryTime >= GetEntryTime(best)))
                {
                    best = entry;
                }

                if (earliest == null || entryTime < GetEntryTime(earliest))
                {
                    earliest = entry;
                }
            }

            return best ?? earliest;
        }

        private DateTime GetEntryTime(NameEntry entry)
        {
            if (!entry.Time.HasValue)
            {
                return DateTime.MinValue;
            }

            // Converted lazily since clock snapshots needed for conversion may arrive after the entry.
            return entry.ResolvedTime ??= _clockTracker.ToDateTime(entry.Time.Value.ClockId, entry.Time.Value.TimestampNs);
        }
    }
}
