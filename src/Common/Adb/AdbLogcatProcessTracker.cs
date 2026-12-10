using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace InstantTraceViewer.Adb
{
    /// <summary>
    /// Tracks PID -> process name (with row-index spans for retroactive naming and PID reuse)
    /// and UID -> package name mappings for Logcat streams and dumps, populated from live ADB
    /// queries (ps / pm list packages) and system log entries.
    /// </summary>
    public sealed class AdbLogcatProcessTracker
    {
        private readonly record struct NameSpan(int StartRow, int EndRow, string Name, int? DeathRow = null);

        // Matches ActivityManager "Start proc" lines across Android versions:
        //   Start proc 12345:com.example.app:remote/u0a123 for activity {com.example.app/com.example.app.MainActivity}
        //   Start proc 3162:com.example.app/1000 for added application com.example.app
        //   Start proc 14815:com.example.app/u0a255 for
        //   Start proc 12345 for activity {com.example.app/com.example.app.MainActivity}   (pre-Android 8)
        private static readonly Regex ActivityManagerStartProc = new(
            @"Start proc (?<pid>\d+)(?::(?<procName>[^\s/]+)/(?<uidToken>\S+))?(?:.*\{(?<packageName>[^\s/]+)/[^\}]*\})?",
            RegexOptions.Compiled);

        // Matches: Process com.example.app (pid 4044) has died: ...
        private static readonly Regex ActivityManagerProcessDied = new(
            @"^Process (?<procName>\S+) \(pid (?<pid>\d+)\) has died",
            RegexOptions.Compiled);

        // Matches: Killing 10698:com.example.app:remote/u0a164i1 (adj 0): ...
        private static readonly Regex ActivityManagerKilling = new(
            @"^Killing (?<pid>\d+):(?<procName>[^\s/]+)/(?<uidToken>\S+)",
            RegexOptions.Compiled);

        // Matches: Force stopping com.example.app appid=10254 user=0: ...
        private static readonly Regex ActivityManagerForceStopping = new(
            @"^Force stopping (?<packageName>\S+) appid=(?<appId>\d+) user=(?<userId>\d+)",
            RegexOptions.Compiled);

        // Matches tombstone header: pid: 12550, tid: 13505, name: MainThread  >>> com.example.app <<<
        private static readonly Regex DebugCrashPid = new(
            @"^pid: (?<pid>\d+), tid: \d+, name: .+ >>> (?<procName>\S+) <<<",
            RegexOptions.Compiled);

        private readonly bool _allowRetroactive;
        private readonly object _writeLock = new();
        private readonly ConcurrentDictionary<int, NameSpan[]> _processSpans = new();
        private readonly ConcurrentDictionary<uint, NameSpan[]> _uidPackageSpans = new();

        public AdbLogcatProcessTracker(bool allowRetroactive = true)
        {
            _allowRetroactive = allowRetroactive;
        }

        public void SetProcessName(int processId, string processName, int rowIndex = 0)
            => RecordMidLife(processId, processName, rowIndex);

        public void AddPackageName(uint uid, string packageName, int rowIndex = 0)
        {
            // Lock-free fast path: already listed in the latest span.
            if (_uidPackageSpans.TryGetValue(uid, out NameSpan[]? current) &&
                current.Length > 0 &&
                ContainsPackageToken(current[^1].Name, packageName))
            {
                return;
            }

            lock (_writeLock)
            {
                if (!_uidPackageSpans.TryGetValue(uid, out NameSpan[]? existing) || existing.Length == 0)
                {
                    int startRow = _allowRetroactive ? 0 : rowIndex;
                    _uidPackageSpans[uid] = [new NameSpan(startRow, int.MaxValue, packageName)];
                    return;
                }

                NameSpan last = existing[^1];
                if (ContainsPackageToken(last.Name, packageName))
                {
                    return;
                }

                // `pm list packages -U` groups multiple package names under the same UID when a sharedUserId is in use
                // (e.g. UID 1000 covers many system packages). Concatenate them so the UID column still surfaces every mapped name.
                string combined = $"{last.Name},{packageName}";
                if (_allowRetroactive || rowIndex <= last.StartRow)
                {
                    var updated = (NameSpan[])existing.Clone();
                    updated[^1] = last with { Name = combined };
                    _uidPackageSpans[uid] = updated;
                    return;
                }

                var next = new NameSpan[existing.Length + 1];
                Array.Copy(existing, next, existing.Length);
                next[existing.Length - 1] = last with { EndRow = rowIndex - 1 };
                next[existing.Length] = new NameSpan(rowIndex, int.MaxValue, combined);
                _uidPackageSpans[uid] = next;
            }
        }

        public string? GetProcessName(int processId, int rowIndex)
            => _processSpans.TryGetValue(processId, out NameSpan[]? spans) ? LookupSpan(spans, rowIndex) : null;

        public string? GetPackageName(uint? uid, int rowIndex)
            => uid.HasValue && _uidPackageSpans.TryGetValue(uid.Value, out NameSpan[]? spans) ? LookupSpan(spans, rowIndex) : null;

        private static string? LookupSpan(NameSpan[] spans, int rowIndex)
        {
            if (spans.Length == 0)
            {
                return null;
            }

            if (spans.Length == 1)
            {
                NameSpan s = spans[0];
                return rowIndex >= s.StartRow && rowIndex <= s.EndRow ? s.Name : null;
            }

            int lo = 0;
            int hi = spans.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                NameSpan s = spans[mid];
                if (rowIndex < s.StartRow)
                {
                    hi = mid - 1;
                }
                else if (rowIndex > s.EndRow)
                {
                    lo = mid + 1;
                }
                else
                {
                    return s.Name;
                }
            }

            return null;
        }

        /// <summary>
        /// Observes a logcat entry at <paramref name="rowIndex"/> to update PID -> process name and UID -> package name mappings.
        /// </summary>
        public void Observe(AdbLogEntry entry, int rowIndex)
        {
            if (entry.Tag == "SystemServer")
            {
                if (entry.ProcessId > 0)
                {
                    RecordMidLife(entry.ProcessId, "system_server", rowIndex);
                }
                return;
            }

            if (entry.Tag == "ActivityManager")
            {
                bool matchedSystemServerMessage = false;

                if (entry.Message.StartsWith("Start proc ", StringComparison.Ordinal))
                {
                    matchedSystemServerMessage = ObserveStartProc(entry.Message, rowIndex);
                }
                else if (entry.Message.StartsWith("Process ", StringComparison.Ordinal))
                {
                    Match match = ActivityManagerProcessDied.Match(entry.Message);
                    if (match.Success && int.TryParse(match.Groups["pid"].Value, out int pid))
                    {
                        RecordDeath(pid, match.Groups["procName"].Value, rowIndex);
                        matchedSystemServerMessage = true;
                    }
                }
                else if (entry.Message.StartsWith("Killing ", StringComparison.Ordinal))
                {
                    Match match = ActivityManagerKilling.Match(entry.Message);
                    if (match.Success && int.TryParse(match.Groups["pid"].Value, out int pid))
                    {
                        string procName = match.Groups["procName"].Value;
                        RecordDeath(pid, procName, rowIndex);
                        RecordUidPackage(match.Groups["uidToken"].Value, null, procName, rowIndex);
                        matchedSystemServerMessage = true;
                    }
                }
                else if (entry.Message.StartsWith("Force stopping ", StringComparison.Ordinal))
                {
                    Match match = ActivityManagerForceStopping.Match(entry.Message);
                    if (match.Success &&
                        uint.TryParse(match.Groups["appId"].Value, out uint appId) &&
                        uint.TryParse(match.Groups["userId"].Value, out uint userId))
                    {
                        AddPackageName(userId * 100000u + appId, match.Groups["packageName"].Value, rowIndex);
                        matchedSystemServerMessage = true;
                    }
                }

                if (matchedSystemServerMessage && entry.ProcessId > 0)
                {
                    RecordMidLife(entry.ProcessId, "system_server", rowIndex);
                }

                return;
            }

            if (entry.Tag == "DEBUG" && entry.Message.StartsWith("pid: ", StringComparison.Ordinal))
            {
                Match match = DebugCrashPid.Match(entry.Message);
                if (match.Success && int.TryParse(match.Groups["pid"].Value, out int pid))
                {
                    RecordMidLife(pid, match.Groups["procName"].Value, rowIndex);
                }
            }
        }

        private bool ObserveStartProc(string message, int rowIndex)
        {
            Match match = ActivityManagerStartProc.Match(message);
            if (!match.Success)
            {
                Debug.WriteLine($"Regex failed to parse ActivityManager 'Start proc' message: {message}");
                return false;
            }

            string? bracePackageName = match.Groups["packageName"].Success ? match.Groups["packageName"].Value : null;
            string? procName = match.Groups["procName"].Success ? match.Groups["procName"].Value : bracePackageName;

            if (!string.IsNullOrEmpty(procName) && int.TryParse(match.Groups["pid"].Value, out int pid))
            {
                RecordBirth(pid, procName, rowIndex);
            }

            if (match.Groups["uidToken"].Success)
            {
                RecordUidPackage(match.Groups["uidToken"].Value, bracePackageName, procName, rowIndex);
            }

            return true;
        }

        private void RecordBirth(int pid, string name, int rowIndex)
        {
            lock (_writeLock)
            {
                if (!_processSpans.TryGetValue(pid, out NameSpan[]? existing) || existing.Length == 0)
                {
                    _processSpans[pid] = [new NameSpan(rowIndex, int.MaxValue, name)];
                    return;
                }

                NameSpan last = existing[^1];
                if (last.StartRow == rowIndex)
                {
                    var updated = (NameSpan[])existing.Clone();
                    updated[^1] = new NameSpan(rowIndex, int.MaxValue, name);
                    _processSpans[pid] = updated;
                    return;
                }

                var next = new NameSpan[existing.Length + 1];
                Array.Copy(existing, next, existing.Length);
                if (last.EndRow == int.MaxValue)
                {
                    next[existing.Length - 1] = last with { EndRow = Math.Max(last.StartRow, rowIndex - 1) };
                }

                next[existing.Length] = new NameSpan(rowIndex, int.MaxValue, name);
                _processSpans[pid] = next;
            }
        }

        private void RecordMidLife(int pid, string name, int rowIndex)
        {
            // Lock-free fast path: already tracked as the current open span with the same name.
            if (_processSpans.TryGetValue(pid, out NameSpan[]? current) && current.Length > 0)
            {
                NameSpan lastFast = current[^1];
                if (lastFast.EndRow == int.MaxValue && lastFast.Name == name)
                {
                    return;
                }
            }

            lock (_writeLock)
            {
                if (!_processSpans.TryGetValue(pid, out NameSpan[]? existing) || existing.Length == 0)
                {
                    int startRow = _allowRetroactive ? 0 : rowIndex;
                    _processSpans[pid] = [new NameSpan(startRow, int.MaxValue, name)];
                    return;
                }

                NameSpan last = existing[^1];
                if (last.Name == name)
                {
                    return;
                }

                // Different process name observed for this PID; split using the saved DeathRow hint if retroactive.
                if (_allowRetroactive && last.DeathRow.HasValue && last.DeathRow.Value < rowIndex)
                {
                    int splitRow = last.DeathRow.Value;
                    var next = new NameSpan[existing.Length + 1];
                    Array.Copy(existing, next, existing.Length);
                    next[existing.Length - 1] = last with { EndRow = splitRow };
                    next[existing.Length] = new NameSpan(splitRow + 1, int.MaxValue, name);
                    _processSpans[pid] = next;
                    return;
                }

                if (rowIndex <= last.StartRow)
                {
                    var updated = (NameSpan[])existing.Clone();
                    updated[^1] = last with { Name = name, DeathRow = null };
                    _processSpans[pid] = updated;
                    return;
                }

                var split = new NameSpan[existing.Length + 1];
                Array.Copy(existing, split, existing.Length);
                split[existing.Length - 1] = last with { EndRow = rowIndex - 1 };
                split[existing.Length] = new NameSpan(rowIndex, int.MaxValue, name);
                _processSpans[pid] = split;
            }
        }

        private void RecordDeath(int pid, string name, int rowIndex)
        {
            lock (_writeLock)
            {
                if (!_processSpans.TryGetValue(pid, out NameSpan[]? existing) || existing.Length == 0)
                {
                    int startRow = _allowRetroactive ? 0 : rowIndex;
                    _processSpans[pid] = [new NameSpan(startRow, int.MaxValue, name, DeathRow: rowIndex)];
                    return;
                }

                NameSpan last = existing[^1];
                if (last.Name == name)
                {
                    // Keep EndRow open so trailing logs flushed after Killing / has died still keep the process name;
                    // record DeathRow as a split hint if a different process later reuses this PID without Start proc.
                    var updated = (NameSpan[])existing.Clone();
                    updated[^1] = last with { DeathRow = rowIndex };
                    _processSpans[pid] = updated;
                    return;
                }

                if (_allowRetroactive && last.DeathRow.HasValue && last.DeathRow.Value < rowIndex)
                {
                    int splitRow = last.DeathRow.Value;
                    var next = new NameSpan[existing.Length + 1];
                    Array.Copy(existing, next, existing.Length);
                    next[existing.Length - 1] = last with { EndRow = splitRow };
                    next[existing.Length] = new NameSpan(splitRow + 1, int.MaxValue, name, DeathRow: rowIndex);
                    _processSpans[pid] = next;
                    return;
                }

                if (rowIndex <= last.StartRow)
                {
                    var updated = (NameSpan[])existing.Clone();
                    updated[^1] = last with { Name = name, DeathRow = rowIndex };
                    _processSpans[pid] = updated;
                    return;
                }

                var split = new NameSpan[existing.Length + 1];
                Array.Copy(existing, split, existing.Length);
                split[existing.Length - 1] = last with { EndRow = rowIndex - 1 };
                split[existing.Length] = new NameSpan(rowIndex, int.MaxValue, name, DeathRow: rowIndex);
                _processSpans[pid] = split;
            }
        }

        private void RecordUidPackage(string uidToken, string? explicitPackageName, string? procName, int rowIndex)
        {
            if (!AndroidUid.TryParseUid(uidToken, out uint uid))
            {
                return;
            }

            string? packageName = explicitPackageName;
            if (string.IsNullOrEmpty(packageName) && !string.IsNullOrEmpty(procName))
            {
                int colonIdx = procName.IndexOf(':');
                packageName = colonIdx > 0 ? procName.Substring(0, colonIdx) : procName;
            }

            if (!string.IsNullOrEmpty(packageName))
            {
                AddPackageName(uid, packageName, rowIndex);
            }
        }

        // Returns true if commaJoinedPackages already lists candidate as a comma-separated token. Wrapping both strings in commas
        // avoids substring false positives (e.g. "com.example" being considered "contained in" "com.example.foo").
        private static bool ContainsPackageToken(string commaJoinedPackages, string candidate)
            => $",{commaJoinedPackages},".Contains($",{candidate},", StringComparison.Ordinal);
    }
}
