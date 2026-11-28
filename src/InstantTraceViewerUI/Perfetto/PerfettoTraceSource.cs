using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using InstantTraceViewer;
using InstantTraceViewer.Perfetto;
using Google.Protobuf;
using Perfetto.Protos;

namespace InstantTraceViewerUI.Perfetto
{
    internal class PerfettoTraceSource : ITraceSource
    {
        public static readonly TraceSourceSchemaColumn ColumnProcess = new TraceSourceSchemaColumn { Name = "Process", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnThread = new TraceSourceSchemaColumn { Name = "Thread", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnSource = new TraceSourceSchemaColumn { Name = "Source", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnName = new TraceSourceSchemaColumn { Name = "Name", DefaultColumnSize = 8.75f };
        public static readonly TraceSourceSchemaColumn ColumnCategory = new TraceSourceSchemaColumn { Name = "Category", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnPriority = new TraceSourceSchemaColumn { Name = "Priority", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnTime = new TraceSourceSchemaColumn { Name = "Time", DefaultColumnSize = 9.00f };
        public static readonly TraceSourceSchemaColumn ColumnData = new TraceSourceSchemaColumn { Name = "Data", DefaultColumnSize = null };

        private static readonly TraceTableSchema _schema = new TraceTableSchema
        {
            Columns = [ColumnProcess, ColumnThread, ColumnSource, ColumnName, ColumnCategory, ColumnPriority, ColumnTime, ColumnData],
            TimestampColumn = ColumnTime,
            ProviderColumn = ColumnSource,
            UnifiedLevelColumn = ColumnPriority,
            UnifiedOpcodeColumn = ColumnCategory,
            ProcessIdColumn = ColumnProcess,
            ThreadIdColumn = ColumnThread,
            NameColumn = ColumnName,
        };

        private readonly FileStream _fileStream;
        private readonly string _displayName;

        private readonly ReaderWriterLockSlim _traceRecordsLock = new ReaderWriterLockSlim();
        private ListBuilder<PerfettoRecord> _traceRecords = new ListBuilder<PerfettoRecord>();
        private int _generationId = 0;
        private readonly CancellationTokenSource _tokenSource = new CancellationTokenSource();
        private readonly Thread _readThread;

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

        public int LostEvents => 0;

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

        private void ReadThread()
        {
            try
            {
                var processor = new PerfettoPacketProcessor();
                using (_fileStream)
                using (var input = new CodedInputStream(_fileStream, leaveOpen: true))
                {
                    // A trace file is a serialized Trace message, which is a sequence of length-prefixed TracePacket fields.
                    // Read one packet at a time so that records can be shown before the whole file is parsed.
                    uint packetTag = WireFormat.MakeTag(Trace.PacketFieldNumber, WireFormat.WireType.LengthDelimited);
                    uint tag;
                    while ((tag = input.ReadTag()) != 0)
                    {
                        _tokenSource.Token.ThrowIfCancellationRequested();
                        if (tag != packetTag)
                        {
                            input.SkipLastField();
                            continue;
                        }

                        var packet = new TracePacket();
                        input.ReadMessage(packet);
                        processor.ProcessPacket(packet);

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
            finally
            {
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
