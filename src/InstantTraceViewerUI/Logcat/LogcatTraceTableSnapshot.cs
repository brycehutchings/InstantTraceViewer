using System;
using InstantTraceViewer;
using InstantTraceViewer.Adb;

namespace InstantTraceViewerUI.Logcat
{
    class LogcatTraceTableSnapshot : ITraceTableSnapshot
    {
        public ListBuilderSnapshot<LogcatRecord> RecordSnapshot { get; init; }

        public AdbLogcatProcessTracker ProcessTracker { get; init; }

        #region ITraceRecordSnapshot
        public TraceTableSchema Schema { get; init; }

        public int RowCount => RecordSnapshot.Count;

        public int GenerationId { get; init; }

        public string GetColumnValueString(int rowIndex, TraceSourceSchemaColumn column, bool allowMultiline = false)
        {
            LogcatRecord traceRecord = RecordSnapshot[rowIndex];

            if (column == LogcatTraceSource.ColumnProcess)
            {
                if (traceRecord.ProcessId == -1)
                {
                    return string.Empty;
                }

                string processName = ProcessTracker?.GetProcessName(traceRecord.ProcessId, rowIndex);
                return !string.IsNullOrEmpty(processName) ? $"{traceRecord.ProcessId} ({processName})" : traceRecord.ProcessId.ToString();
            }
            else if (column == LogcatTraceSource.ColumnThread)
            {
                return traceRecord.ThreadId == -1 ? string.Empty : traceRecord.ThreadId.ToString();
            }
            else if (column == LogcatTraceSource.ColumnUid)
            {
                if (!traceRecord.Uid.HasValue)
                {
                    return string.Empty;
                }

                // Prefer the canonical Android AID name for well-known system UIDs; those UIDs are
                // shared by many packages and the joined package list would be huge and unhelpful.
                if (AndroidUid.KnownSystemNames.TryGetValue(traceRecord.Uid.Value, out var aidName))
                {
                    return $"{traceRecord.Uid.Value} ({aidName})";
                }

                string packageName = ProcessTracker?.GetPackageName(traceRecord.Uid, rowIndex);
                return !string.IsNullOrEmpty(packageName)
                    ? $"{traceRecord.Uid.Value} ({packageName})"
                    : traceRecord.Uid.Value.ToString();
            }
            else if (column == LogcatTraceSource.ColumnPriority)
            {
                return traceRecord.Priority.ToString();
            }
            else if (column == LogcatTraceSource.ColumnTime)
            {
                return traceRecord.Timestamp == default ? string.Empty : FriendlyStringify.ToString(traceRecord.Timestamp);
            }
            else if (column == LogcatTraceSource.ColumnBufferId)
            {
                return traceRecord.LogId == AdbLogId.Unknown ? string.Empty : traceRecord.LogId.ToString();
            }
            else if (column == LogcatTraceSource.ColumnTag)
            {
                return traceRecord.Tag;
            }
            else if (column == LogcatTraceSource.ColumnMessage)
            {
                return traceRecord.Message;
            }

            throw new NotImplementedException();
        }

        public string GetColumnValueNameForId(int rowIndex, TraceSourceSchemaColumn column)
        {
            if (column == LogcatTraceSource.ColumnProcess)
            {
                return ProcessTracker?.GetProcessName(RecordSnapshot[rowIndex].ProcessId, rowIndex);
            }
            if (column == LogcatTraceSource.ColumnThread)
            {
                return null;
            }
            if (column == LogcatTraceSource.ColumnUid)
            {
                var record = RecordSnapshot[rowIndex];
                if (!record.Uid.HasValue)
                {
                    return null;
                }
                return AndroidUid.KnownSystemNames.TryGetValue(record.Uid.Value, out var aidName) ? aidName : ProcessTracker?.GetPackageName(record.Uid, rowIndex);
            }
            throw new NotSupportedException();
        }

        public DateTime GetColumnValueDateTime(int rowIndex, TraceSourceSchemaColumn column)
            => column == LogcatTraceSource.ColumnTime ? RecordSnapshot[rowIndex].Timestamp :
               throw new NotSupportedException();

        public int GetColumnValueInt(int rowIndex, TraceSourceSchemaColumn column)
            => column == LogcatTraceSource.ColumnProcess ? RecordSnapshot[rowIndex].ProcessId :
               column == LogcatTraceSource.ColumnThread ? RecordSnapshot[rowIndex].ThreadId :
               column == LogcatTraceSource.ColumnUid ? (RecordSnapshot[rowIndex].Uid.HasValue ? (int)RecordSnapshot[rowIndex].Uid.Value : -1) :
               throw new NotSupportedException();

        public UnifiedLevel GetColumnValueUnifiedLevel(int rowIndex, TraceSourceSchemaColumn column)
            => column == LogcatTraceSource.ColumnPriority ? ConvertPriority(RecordSnapshot[rowIndex].Priority) :
               throw new NotSupportedException();

        public UnifiedOpcode GetColumnValueUnifiedOpcode(int rowIndex, TraceSourceSchemaColumn column)
            => throw new NotSupportedException();

        private UnifiedLevel ConvertPriority(AdbLogPriority priority)
            => priority == AdbLogPriority.Fatal ? UnifiedLevel.Fatal :
               priority == AdbLogPriority.Error ? UnifiedLevel.Error :
               priority == AdbLogPriority.Warn ? UnifiedLevel.Warning :
               priority == AdbLogPriority.Verbose ? UnifiedLevel.Verbose :
               priority == AdbLogPriority.Debug ? UnifiedLevel.Verbose : UnifiedLevel.Info;
        #endregion
    }
}