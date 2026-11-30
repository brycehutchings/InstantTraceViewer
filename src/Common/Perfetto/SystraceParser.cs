namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// A systrace event, from an atrace/trace_marker write (ftrace print event) or a kernel event that mimics the systrace
    /// format (e.g. tracing_mark_write emitted by display or GPU drivers).
    /// </summary>
    internal record struct SystracePoint(char Phase, int Tgid, string Name, long Value, string TrackName);

    /// <summary>
    /// Converts systrace events into records, modeled after trace_processor's SystraceParser.
    /// Supported trace_marker formats:
    ///   B|tgid|name                  Begin thread-scoped slice
    ///   E[|tgid]                     End thread-scoped slice
    ///   I|tgid|name                  Instant on thread
    ///   S|tgid|name|cookie           Begin async slice
    ///   F|tgid|name|cookie           End async slice
    ///   N|tgid|track|name            Instant on named track
    ///   G|tgid|track|name|cookie     Begin async slice on named track
    ///   H|tgid|track[|name]|cookie   End async slice on named track
    ///   C|tgid|name|value[|group]    Counter
    /// Events must be given in timestamp order so that slice begins and ends match.
    /// </summary>
    internal class SystraceParser
    {
        // Open thread-scoped slices, keyed by tid.
        private readonly Dictionary<int, Stack<(string Name, int Pid)>> _threadSlices = new();

        // Open async slices on named tracks, keyed by (tgid, track, cookie).
        private readonly Dictionary<(int Tgid, string Track, long Cookie), Stack<string>> _trackSlices = new();

        /// <summary>
        /// Parses a trace_marker write. Returns null if it isn't a systrace event.
        /// </summary>
        public static SystracePoint? ParsePrint(string buf)
        {
            string[] fields = buf.TrimEnd('\n', '\0').Split('|');
            if (fields[0].Length == 0)
            {
                return null;
            }

            int tgid = 0;
            bool hasTgid = fields.Length > 1 && int.TryParse(fields[1], out tgid);
            string Field(int index) => index < fields.Length ? fields[index] : string.Empty;

            switch (fields[0][0])
            {
                case 'B':
                    {
                        if (!hasTgid)
                        {
                            return null;
                        }

                        // The name is everything after the tgid, and may itself contain '|'.
                        string name = fields.Length > 2 ? string.Join('|', fields, 2, fields.Length - 2) : string.Empty;
                        return new SystracePoint('B', tgid, name.Length == 0 ? "[empty slice name]" : name, 0, null);
                    }
                case 'E':
                    // Some non-Android traces (e.g. Flutter) use just "E". End events are thread-scoped anyway.
                    return new SystracePoint('E', tgid, null, 0, null);
                case 'I':
                    return hasTgid && Field(2).Length > 0 ? new SystracePoint('I', tgid, Field(2), 0, null) : null;
                case 'S':
                case 'F':
                    return hasTgid && Field(2).Length > 0 && long.TryParse(Field(3), out long cookie)
                        ? new SystracePoint(fields[0][0], tgid, Field(2), cookie, null)
                        : null;
                case 'N':
                    return hasTgid && Field(2).Length > 0 && Field(3).Length > 0 ? new SystracePoint('N', tgid, Field(3), 0, Field(2)) : null;
                case 'G':
                    return hasTgid && Field(2).Length > 0 && Field(3).Length > 0 && long.TryParse(Field(4), out long beginCookie)
                        ? new SystracePoint('G', tgid, Field(3), beginCookie, Field(2))
                        : null;
                case 'H':
                    {
                        string cookieField = Field(4).Length == 0 ? Field(3) : Field(4);
                        return hasTgid && Field(2).Length > 0 && long.TryParse(cookieField, out long endCookie)
                            ? new SystracePoint('H', tgid, Field(4).Length == 0 ? null : Field(3), endCookie, Field(2))
                            : null;
                    }
                case 'C':
                    // Chromium may append a category group, which is ignored like trace_processor does.
                    return hasTgid && Field(2).Length > 0 && long.TryParse(Field(3), out long value) ? new SystracePoint('C', tgid, Field(2), value, null) : null;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Converts an event written by thread <paramref name="tid"/> into a record. Returns false for an end with no matching begin.
        /// </summary>
        public bool TryCreateRecord(in SystracePoint point, int tid, out PerfettoRecord record)
        {
            record = new PerfettoRecord { Source = Source.FTrace, Priority = Priority.Info, Tid = tid, Pid = point.Tgid, Name = point.Name };
            switch (point.Phase)
            {
                case 'B':
                    record.Type = EventType.Begin;
                    GetOrAdd(_threadSlices, tid).Push((point.Name, point.Tgid));
                    return true;
                case 'E':
                    {
                        if (!_threadSlices.TryGetValue(tid, out var stack) || !stack.TryPop(out var slice))
                        {
                            return false; // Unmatched end, e.g. its begin was before the trace started.
                        }

                        record.Name = slice.Name;
                        record.Pid = slice.Pid;
                        record.Type = EventType.End;
                        return true;
                    }
                case 'I':
                    return true;
                case 'S':
                case 'F':
                    record.Type = point.Phase == 'S' ? EventType.Begin : EventType.End;
                    record.NamedValues = [new NamedValue("cookie", point.Value)];
                    return true;
                case 'N':
                    record.NamedValues = [new NamedValue("track", point.TrackName)];
                    return true;
                case 'G':
                    record.Type = EventType.Begin;
                    record.NamedValues = [new NamedValue("track", point.TrackName), new NamedValue("cookie", point.Value)];
                    GetOrAdd(_trackSlices, (point.Tgid, point.TrackName, point.Value)).Push(point.Name);
                    return true;
                case 'H':
                    {
                        string name = point.Name;
                        if (_trackSlices.TryGetValue((point.Tgid, point.TrackName, point.Value), out var stack) && stack.TryPop(out string beginName))
                        {
                            name ??= beginName;
                        }

                        if (name == null)
                        {
                            return false; // Unmatched end.
                        }

                        record.Name = name;
                        record.Type = EventType.End;
                        record.NamedValues = [new NamedValue("track", point.TrackName), new NamedValue("cookie", point.Value)];
                        return true;
                    }
                case 'C':
                    record.Type = EventType.Counter;
                    record.Priority = Priority.Verbose;
                    record.NamedValues = [new NamedValue("value", point.Value)];
                    return true;
                default:
                    return false;
            }
        }

        private static TValue GetOrAdd<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) where TValue : new()
        {
            if (!dictionary.TryGetValue(key, out TValue value))
            {
                value = new TValue();
                dictionary.Add(key, value);
            }
            return value;
        }
    }
}
