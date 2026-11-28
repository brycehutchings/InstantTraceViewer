using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using InstantTraceViewer;
using InstantTraceViewer.Perfetto;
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

        // Perfetto parsing is quite slow and must be sorted at the end, so events can't stream out as they are parsed. So we indicate preprocessing is happening until all of the data is ready.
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
                Trace trace;
                using (_fileStream)
                {
                    trace = Trace.Parser.ParseFrom(_fileStream);
                }

                var processor = new PerfettoPacketProcessor();
                foreach (var packet in trace.Packet)
                {
                    _tokenSource.Token.ThrowIfCancellationRequested();
                    processor.ProcessPacket(packet);
                }

                List<PerfettoRecord> records = processor.TakeRecords(_tokenSource.Token);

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
    }
}