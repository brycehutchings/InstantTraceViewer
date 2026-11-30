using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using Hexa.NET.ImGui;
using InstantTraceViewer;
using InstantTraceViewer.Perfetto;

namespace InstantTraceViewerUI.Perfetto
{
    internal class PerfettoTraceSource : ITraceSource, ITraceSourceGuiExtensions
    {
        public static readonly TraceSourceSchemaColumn ColumnProcess = new TraceSourceSchemaColumn { Name = "Process", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnThread = new TraceSourceSchemaColumn { Name = "Thread", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnUid = new TraceSourceSchemaColumn { Name = "Uid", DefaultColumnSize = 5.00f };
        public static readonly TraceSourceSchemaColumn ColumnSource = new TraceSourceSchemaColumn { Name = "Source", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnName = new TraceSourceSchemaColumn { Name = "Name", DefaultColumnSize = 8.75f };
        public static readonly TraceSourceSchemaColumn ColumnType = new TraceSourceSchemaColumn { Name = "Type", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnCategory = new TraceSourceSchemaColumn { Name = "Category", DefaultColumnSize = 5.00f };
        public static readonly TraceSourceSchemaColumn ColumnPriority = new TraceSourceSchemaColumn { Name = "Priority", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnTime = new TraceSourceSchemaColumn { Name = "Time", DefaultColumnSize = 9.00f };
        public static readonly TraceSourceSchemaColumn ColumnData = new TraceSourceSchemaColumn { Name = "Data", DefaultColumnSize = null };

        internal static readonly TraceTableSchema Schema = new TraceTableSchema
        {
            Columns = [ColumnProcess, ColumnThread, ColumnUid, ColumnSource, ColumnName, ColumnType, ColumnCategory, ColumnPriority, ColumnTime, ColumnData],
            TimestampColumn = ColumnTime,
            ProviderColumn = ColumnSource,
            UnifiedLevelColumn = ColumnPriority,
            UnifiedOpcodeColumn = ColumnType,
            ProcessIdColumn = ColumnProcess,
            ThreadIdColumn = ColumnThread,
            UidColumn = ColumnUid,
            NameColumn = ColumnName,
        };

        public static readonly string[] FileExtensions = [".perfetto-trace", ".perfetto_trace", ".pftrace", ".perfetto-trace.gz", ".perfetto_trace.gz", ".pftrace.gz"];

        public static bool IsPerfettoFile(string path)
            => Array.Exists(FileExtensions, extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

        private readonly FileStream _fileStream;
        private readonly string _displayName;

        private readonly ReaderWriterLockSlim _traceRecordsLock = new ReaderWriterLockSlim();
        private ListBuilder<PerfettoRecord> _traceRecords = new ListBuilder<PerfettoRecord>();
        private int _generationId = 0;
        private readonly CancellationTokenSource _tokenSource = new CancellationTokenSource();
        private readonly Thread _readThread;
        private volatile string _loadError;
        private volatile int _lostEvents;

        public PerfettoTraceSource(string perfettoPath)
        {
            _fileStream = new FileStream(perfettoPath, FileMode.Open, FileAccess.Read);
            _displayName = Path.GetFileName(perfettoPath);

            _readThread = new Thread(ReadThread);
            _readThread.Start();
        }

        public string DisplayName => $"{_displayName} (Perfetto)";

        public bool CanClear => false;

        public void Clear() => throw new NotSupportedException();

        public bool CanPause => false;
        public bool IsPaused => false;

        public void TogglePause()
        {
            throw new NotImplementedException();
        }

        // Packets that were skipped: malformed, or depending on incremental state that was lost with dropped packets.
        public int LostEvents => _lostEvents;

        // Perfetto records must be sorted before they are shown. Unless the trace has service events that allow records to be released
        // incrementally (write_into_file traces), nothing can be shown until the whole trace has been parsed.
        public bool IsPreprocessingData { get; private set; } = true;

        public ITraceTableSnapshot CreateSnapshot()
        {
            _traceRecordsLock.EnterReadLock();
            try
            {
                return new PerfettoTraceTableSnapshot
                {
                    RecordSnapshot = _traceRecords.CreateSnapshot(),
                    GenerationId = _generationId,
                    Schema = Schema,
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
            ImGui.TextUnformatted("Trace partially loaded");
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

        private void ReadThread()
        {
            var processor = new PerfettoPacketProcessor();
            int packetCount = 0;
            try
            {
                using (_fileStream)
                using (Stream stream = PerfettoTraceFile.OpenTraceStream(_fileStream))
                {
                    // Read one packet at a time so that records can be shown before the whole file is parsed.
                    foreach (var packet in PerfettoTraceFile.ReadPackets(stream, processor.OnMalformedPacket))
                    {
                        _tokenSource.Token.ThrowIfCancellationRequested();
                        processor.ProcessPacket(packet);
                        packetCount++;

                        // Traces recorded with write_into_file contain service events that allow records to be released early.
                        AddRecords(processor.TakeReadyRecords(_tokenSource.Token));
                    }
                }

                AddRecords(processor.TakeRecords(_tokenSource.Token));
            }
            catch (OperationCanceledException)
            {
                // Trace source is being disposed.
            }
            catch (Exception ex)
            {
                // Show whatever was read before the error (e.g. a truncated or corrupt file).
                _loadError = $"Failed to read the trace after {packetCount:N0} packets:\n\n{ex.Message}";
                try
                {
                    AddRecords(processor.TakeRecords(_tokenSource.Token));
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                _lostEvents = processor.SkippedPacketCount + processor.MalformedPacketCount + processor.InvalidTrackEventCount;
                IsPreprocessingData = false;
            }
        }

        private void AddRecords(List<PerfettoRecord> records)
        {
            if (records.Count == 0)
            {
                return;
            }

            _traceRecordsLock.EnterWriteLock();
            try
            {
                foreach (var record in records)
                {
                    _traceRecords.Add(record);
                }
            }
            finally
            {
                _traceRecordsLock.ExitWriteLock();
            }

            IsPreprocessingData = false;
        }
    }
}
