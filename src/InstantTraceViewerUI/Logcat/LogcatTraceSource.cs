using Hexa.NET.ImGui;
using InstantTraceViewer;
using InstantTraceViewer.Adb;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace InstantTraceViewerUI.Logcat
{
    internal class LogcatTraceSource : ITraceSource, ITraceSourceGuiExtensions
    {
        public static readonly TraceSourceSchemaColumn ColumnProcess = new TraceSourceSchemaColumn { Name = "Process", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnThread = new TraceSourceSchemaColumn { Name = "Thread", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnUid = new TraceSourceSchemaColumn { Name = "Uid", DefaultColumnSize = 8.75f };
        public static readonly TraceSourceSchemaColumn ColumnBufferId = new TraceSourceSchemaColumn { Name = "BufferId", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnTag = new TraceSourceSchemaColumn { Name = "Tag", Colorize = true, DefaultColumnSize = 8.75f };
        public static readonly TraceSourceSchemaColumn ColumnPriority = new TraceSourceSchemaColumn { Name = "Priority", DefaultColumnSize = 3.75f };
        public static readonly TraceSourceSchemaColumn ColumnTime = new TraceSourceSchemaColumn { Name = "Time", DefaultColumnSize = 9.00f };
        public static readonly TraceSourceSchemaColumn ColumnMessage = new TraceSourceSchemaColumn { Name = "Message", DefaultColumnSize = null };

        private static readonly TraceTableSchema _schema = new TraceTableSchema
        {
            Columns = [ColumnProcess, ColumnThread, ColumnUid, ColumnBufferId, ColumnTag, ColumnPriority, ColumnTime, ColumnMessage],
            TimestampColumn = ColumnTime,
            UnifiedLevelColumn = ColumnPriority,
            ProcessIdColumn = ColumnProcess,
            ThreadIdColumn = ColumnThread,
            UidColumn = ColumnUid,
            ProviderColumn = ColumnBufferId,
            NameColumn = ColumnTag,
        };

        private readonly ReaderWriterLockSlim _traceRecordsLock = new ReaderWriterLockSlim();
        private ListBuilder<LogcatRecord> _traceRecords = new ListBuilder<LogcatRecord>();
        private AdbLogcatProcessTracker _processTracker = new(allowRetroactive: false);
        private int _rowCount = 0;
        private int _generationId = 0;
        private readonly CancellationTokenSource _tokenSource = new CancellationTokenSource();
        private readonly AdbClient _adbClient;
        private readonly AdbDevice _device;
        private DateTimeOffset? _lastReceivedTimestamp;
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(5);

        private enum ConnectionState
        {
            Connecting,
            Connected,
            WaitingToReconnect,
        }

        private volatile ConnectionState _connectionState; // Starts as Connecting.
        private volatile string _connectionError;
        private readonly SemaphoreSlim _reconnectRequested = new SemaphoreSlim(0, 1);

        public LogcatTraceSource(AdbClient adbClient, AdbDevice device)
        {
            _adbClient = adbClient;
            _device = device;
            Task.Run(RunLogcatAsync);
        }

        public string DisplayName => $"{_device.Product} {_device.Model} {_device.Serial} (Logcat)";

        public bool CanClear => _connectionState == ConnectionState.Connected;

        public void Clear()
        {
            _adbClient.ExecuteShellCommandAsync(_device, "logcat -c", CancellationToken.None).GetAwaiter().GetResult();

            // Populate a fresh tracker so existing snapshots keep their prior row-index spans intact.
            var newTracker = new AdbLogcatProcessTracker(allowRetroactive: false);
            RefreshProcessAndPackageNamesAsync(newTracker, CancellationToken.None).GetAwaiter().GetResult();

            _traceRecordsLock.EnterWriteLock();
            try
            {
                _traceRecords = new();
                _processTracker = newTracker;
                _rowCount = 0;
                _generationId++;
            }
            finally
            {
                _traceRecordsLock.ExitWriteLock();
            }
        }

        private async Task RefreshProcessAndPackageNamesAsync(AdbLogcatProcessTracker tracker, CancellationToken cancellationToken)
        {
            int currentRowIndex;
            _traceRecordsLock.EnterReadLock();
            try
            {
                currentRowIndex = tracker == _processTracker ? _rowCount : 0;
            }
            finally
            {
                _traceRecordsLock.ExitReadLock();
            }

            foreach (var process in await _adbClient.ListProcessesAsync(_device, cancellationToken))
            {
                tracker.SetProcessName(process.ProcessId, process.Name, currentRowIndex);
            }

            foreach (var package in await _adbClient.ListPackagesAsync(_device, cancellationToken))
            {
                tracker.AddPackageName(package.Uid, package.PackageName, currentRowIndex);
            }
        }

        public bool CanPause => true;
        public bool IsPaused { get; private set; }
        public void TogglePause()
        {
            IsPaused = !IsPaused;
        }

        // Logcat is real-time which means it's expected that data never stops coming in, so no need to indicate to user it is loading.
        public bool IsPreprocessingData => false;

        public int LostEvents => 0;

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
            if (_tokenSource.IsCancellationRequested)
            {
                return;
            }

            var state = _connectionState;
            if (state == ConnectionState.Connected)
            {
                return;
            }

            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Button, AppTheme.WarningColor);
            ImGui.BeginDisabled(state == ConnectionState.Connecting);
            if (ImGui.Button(state == ConnectionState.Connecting ? "Connecting to Logcat..." : "Reconnect") && _reconnectRequested.CurrentCount == 0)
            {
                _reconnectRequested.Release();
            }
            ImGui.EndDisabled();
            ImGui.PopStyleColor();
            string error = _connectionError;
            if (error != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(error);
                ImGui.EndTooltip();
            }
        }

        public void RenderActiveWindows(IUiCommands uiCommands)
        {
        }

        // Reads logcat until disposed, reconnecting every ReconnectInterval (or immediately when the user clicks) whenever the stream ends or fails.
        private async Task RunLogcatAsync()
        {
            try
            {
                while (true)
                {
                    _connectionState = ConnectionState.Connecting;
                    using var attemptTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_tokenSource.Token);
                    attemptTokenSource.CancelAfter(ConnectionTimeout);
                    try
                    {
                        await ReadLogcatAsync(attemptTokenSource.Token, () =>
                        {
                            // Limit setup time, but allow a connected stream to remain idle indefinitely.
                            attemptTokenSource.CancelAfter(Timeout.InfiniteTimeSpan);
                            _connectionState = ConnectionState.Connected;
                        });
                        _connectionError = "Logcat stream ended unexpectedly.";
                    }
                    catch (OperationCanceledException) when (!_tokenSource.IsCancellationRequested)
                    {
                        _connectionError = $"Connecting to Logcat timed out after {ConnectionTimeout.TotalSeconds} seconds.";
                    }
                    catch (Exception ex)
                    {
                        // This can happen if the ADB server is killed or the device is unplugged. Disposal is handled by the wait below.
                        _connectionError = $"Unexpected error occurred while reading logcat:\n\n{ex}";
                    }

                    // Discard a click that raced with the previous wait ending.
                    _reconnectRequested.Wait(0);
                    _connectionState = ConnectionState.WaitingToReconnect;
                    await _reconnectRequested.WaitAsync(ReconnectInterval, _tokenSource.Token);
                }
            }
            catch (OperationCanceledException) when (_tokenSource.IsCancellationRequested)
            {
                // Trace source is being disposed because the user is closing us.
            }
        }

        private async Task ReadLogcatAsync(CancellationToken cancellationToken, Action onConnected)
        {
            void AddTraceRecord(AdbLogEntry entry, LogcatRecord record)
            {
                _traceRecordsLock.EnterWriteLock();
                try
                {
                    int rowIndex = _rowCount++;
                    _processTracker.Observe(entry, rowIndex);
                    _traceRecords.Add(record);
                }
                finally
                {
                    _traceRecordsLock.ExitWriteLock();
                }
            }

            await RefreshProcessAndPackageNamesAsync(_processTracker, cancellationToken);

            await foreach (AdbLogEntry androidLogEntry in _adbClient.RunLogServiceAsync(
                _device,
                [AdbLogId.Main, AdbLogId.Crash, AdbLogId.System, AdbLogId.Security, AdbLogId.Radio],
                cancellationToken,
                afterTimestamp: _lastReceivedTimestamp,
                onConnected: onConnected))
            {
                // Advance the timestamp even while paused so reconnect does not replay intentionally skipped events.
                // Retain this high-water mark across Clear and reconnect to avoid replaying previously received events.
                if (!_lastReceivedTimestamp.HasValue || androidLogEntry.TimeStamp > _lastReceivedTimestamp.Value)
                {
                    _lastReceivedTimestamp = androidLogEntry.TimeStamp;
                }

                if (IsPaused)
                {
                    continue;
                }

                AddTraceRecord(androidLogEntry, new LogcatRecord
                {
                    ProcessId = androidLogEntry.ProcessId,
                    ThreadId = androidLogEntry.ThreadId,
                    Uid = androidLogEntry.Uid,
                    Timestamp = androidLogEntry.TimeStamp.ToLocalTime().DateTime,
                    Priority = androidLogEntry.Priority,
                    Message = androidLogEntry.Message,
                    Tag = androidLogEntry.Tag,
                    LogId = androidLogEntry.Id,
                });
            }
        }
    }
}
