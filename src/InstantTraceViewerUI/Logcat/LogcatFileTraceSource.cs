using System;
using System.IO;
using System.Threading;
using Hexa.NET.ImGui;
using InstantTraceViewer;
using InstantTraceViewer.Adb;

namespace InstantTraceViewerUI.Logcat
{
    internal class LogcatFileTraceSource : ITraceSource, ITraceSourceGuiExtensions
    {
        private static readonly TraceTableSchema SchemaWithUid = new TraceTableSchema
        {
            Columns = [
                LogcatTraceSource.ColumnProcess,
                LogcatTraceSource.ColumnThread,
                LogcatTraceSource.ColumnUid,
                LogcatTraceSource.ColumnTag,
                LogcatTraceSource.ColumnPriority,
                LogcatTraceSource.ColumnTime,
                LogcatTraceSource.ColumnMessage,
            ],
            TimestampColumn = LogcatTraceSource.ColumnTime,
            UnifiedLevelColumn = LogcatTraceSource.ColumnPriority,
            ProcessIdColumn = LogcatTraceSource.ColumnProcess,
            ThreadIdColumn = LogcatTraceSource.ColumnThread,
            UidColumn = LogcatTraceSource.ColumnUid,
            NameColumn = LogcatTraceSource.ColumnTag,
        };

        private static readonly TraceTableSchema SchemaWithoutUid = new TraceTableSchema
        {
            Columns = [
                LogcatTraceSource.ColumnProcess,
                LogcatTraceSource.ColumnThread,
                LogcatTraceSource.ColumnTag,
                LogcatTraceSource.ColumnPriority,
                LogcatTraceSource.ColumnTime,
                LogcatTraceSource.ColumnMessage,
            ],
            TimestampColumn = LogcatTraceSource.ColumnTime,
            UnifiedLevelColumn = LogcatTraceSource.ColumnPriority,
            ProcessIdColumn = LogcatTraceSource.ColumnProcess,
            ThreadIdColumn = LogcatTraceSource.ColumnThread,
            NameColumn = LogcatTraceSource.ColumnTag,
        };

        private readonly string _displayName;
        private readonly StreamReader _reader;
        private readonly int _defaultYear;
        private readonly TraceTableSchema _schema;
        private readonly ReaderWriterLockSlim _traceRecordsLock = new();
        private ListBuilder<LogcatRecord> _traceRecords = new();
        private AdbLogcatProcessTracker _processTracker = new(allowRetroactive: true);
        private int _generationId = 0;
        private readonly CancellationTokenSource _tokenSource = new();
        private volatile string _loadError;

        public LogcatFileTraceSource(string filePath)
        {
            _displayName = $"{Path.GetFileName(filePath)} (Logcat)";
            _defaultYear = File.GetLastWriteTime(filePath).Year;
            AdbLogcatTextParser.SniffFile(filePath, out bool hasUid);
            _schema = hasUid ? SchemaWithUid : SchemaWithoutUid;

            var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _reader = new StreamReader(stream);

            new Thread(ReadRows) { IsBackground = true }.Start();
        }

        public string DisplayName => _displayName;

        public bool CanClear => false;
        public void Clear() => throw new NotSupportedException();

        public bool CanPause => false;
        public bool IsPaused => false;
        public void TogglePause() => throw new NotSupportedException();

        public int LostEvents => 0;

        // Parse the full dump before publishing so retroactive process names are finalized and snapshots remain immutable.
        public bool IsPreprocessingData { get; private set; } = true;

        public ITraceTableSnapshot CreateSnapshot()
        {
            _traceRecordsLock.EnterReadLock();
            try
            {
                return new LogcatTraceTableSnapshot
                {
                    RecordSnapshot = _traceRecords.CreateSnapshot(),
                    ProcessTracker = _processTracker,
                    GenerationId = _generationId,
                    Schema = _schema,
                };
            }
            finally
            {
                _traceRecordsLock.ExitReadLock();
            }
        }

        public void Dispose()
        {
            _tokenSource.Cancel();
        }

        public void RenderToolstripExtras(IUiCommands uiCommands)
        {
            string error = _loadError;
            if (error == null)
            {
                return;
            }

            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, AppTheme.WarningColor);
            ImGui.TextUnformatted("Logcat file partially loaded");
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(error);
                ImGui.EndTooltip();
            }
        }

        public void RenderActiveWindows(IUiCommands uiCommands)
        {
        }

        private void ReadRows()
        {
            var records = new ListBuilder<LogcatRecord>();
            var tracker = new AdbLogcatProcessTracker(allowRetroactive: true);
            int rowIndex = 0;

            try
            {
                foreach (AdbLogEntry entry in AdbLogcatTextParser.Parse(_reader, _defaultYear, _tokenSource.Token))
                {
                    tracker.Observe(entry, rowIndex++);
                    records.Add(new LogcatRecord
                    {
                        ProcessId = entry.ProcessId,
                        ThreadId = entry.ThreadId,
                        Uid = entry.Uid,
                        Priority = entry.Priority,
                        LogId = entry.Id,
                        Tag = entry.Tag,
                        Message = entry.Message,
                        Timestamp = entry.TimeStamp.DateTime,
                    });
                }
            }
            catch (Exception ex)
            {
                // Show whatever was read before the error (e.g. the file became unreadable).
                _loadError = $"Failed to read the Logcat file after {rowIndex:N0} rows:\n\n{ex.Message}";
            }
            finally
            {
                _reader.Dispose();
            }

            if (!_tokenSource.IsCancellationRequested)
            {
                _traceRecordsLock.EnterWriteLock();
                try
                {
                    _traceRecords = records;
                    _processTracker = tracker;
                    _generationId++;
                }
                finally
                {
                    _traceRecordsLock.ExitWriteLock();
                }
            }

            IsPreprocessingData = false;
        }
    }
}
