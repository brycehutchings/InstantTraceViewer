using Hexa.NET.ImGui;
using InstantTraceViewer;
using InstantTraceViewer.Adb;
using InstantTraceViewer.Perfetto;
using Perfetto.Protos;
using Perfetto.Protos.Ipc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace InstantTraceViewerUI.Perfetto
{
    /// <summary>
    /// Streams a live Perfetto tracing session from an Android device by acting as a consumer of the device's tracing
    /// service over adb. Buffers are periodically flushed and read, and records are appended once Perfetto's service
    /// events indicate they can be sorted.
    /// </summary>
    internal class LivePerfettoTraceSource : ITraceSource, ITraceSourceGuiExtensions
    {
        private const string ConsumerSocketPath = "/dev/socket/traced_consumer";
        private const uint FlushTimeoutMs = 5000;
        private const int CyclesPerTraceStatsUpdate = 10;
        private static readonly TimeSpan ReadInterval = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(5);

        private enum ConnectionState
        {
            Connecting,
            Connected,
            WaitingToReconnect,
        }

        private readonly AdbClient _adbClient;
        private readonly AdbDevice _device;
        private readonly string _configName;
        private readonly TraceConfig _traceConfig;
        private readonly IReadOnlyList<string> _configAdjustments;

        private readonly ReaderWriterLockSlim _traceRecordsLock = new ReaderWriterLockSlim();
        private ListBuilder<PerfettoRecord> _traceRecords = new ListBuilder<PerfettoRecord>();
        private int _generationId = 0;
        private readonly CancellationTokenSource _tokenSource = new CancellationTokenSource();

        private volatile ConnectionState _connectionState; // Starts as Connecting.
        private volatile string _connectionError;
        private readonly SemaphoreSlim _reconnectRequested = new SemaphoreSlim(0, 1);

        // Lost data is reported by the tracing service in chunks (the unit of data a producer commits), not events.
        private int _lostChunksFromPreviousSessions;
        private volatile int _lostChunksFromCurrentSession;

        public LivePerfettoTraceSource(AdbClient adbClient, AdbDevice device, string configName, TraceConfig traceConfig)
        {
            _adbClient = adbClient;
            _device = device;
            _configName = configName;
            (_traceConfig, _configAdjustments) = PerfettoLiveTraceConfig.Prepare(traceConfig);
            Task.Run(RunAsync);
        }

        public string DisplayName => $"{_device.Product} {_device.Model} {_device.Serial} (Perfetto: {_configName})";

        public bool CanClear => true;

        public void Clear()
        {
            _traceRecordsLock.EnterWriteLock();
            try
            {
                _traceRecords = new();
                _generationId++;
            }
            finally
            {
                _traceRecordsLock.ExitWriteLock();
            }
        }

        public bool CanPause => true;
        public bool IsPaused { get; private set; }
        public void TogglePause()
        {
            IsPaused = !IsPaused;
        }

        // Live data never stops coming in, so there is no need to indicate to the user that it is loading.
        public bool IsPreprocessingData => false;

        public int LostEvents => _lostChunksFromPreviousSessions + _lostChunksFromCurrentSession;

        public ITraceTableSnapshot CreateSnapshot()
        {
            _traceRecordsLock.EnterReadLock();
            try
            {
                return new PerfettoTraceTableSnapshot
                {
                    RecordSnapshot = _traceRecords.CreateSnapshot(),
                    GenerationId = _generationId,
                    Schema = PerfettoTraceSource.Schema,
                };
            }
            finally
            {
                _traceRecordsLock.ExitReadLock();
            }
        }

        public void Dispose()
        {
            // Closing the connection makes the tracing service end the session.
            _tokenSource.Cancel();
        }

        public void RenderToolstripExtras(IUiCommands uiCommands)
        {
            if (_tokenSource.IsCancellationRequested)
            {
                return;
            }

            var state = _connectionState;
            if (state != ConnectionState.Connected)
            {
                ImGui.SameLine();
                ImGui.PushStyleColor(ImGuiCol.Button, AppTheme.WarningColor);
                ImGui.BeginDisabled(state == ConnectionState.Connecting);
                if (ImGui.Button(state == ConnectionState.Connecting ? "Starting Perfetto session..." : "Restart session") && _reconnectRequested.CurrentCount == 0)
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

            if (_configAdjustments.Count > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("(config adjusted)");
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.TextUnformatted($"The trace config was adjusted for live viewing:\n\n{string.Join("\n", _configAdjustments)}");
                    ImGui.EndTooltip();
                }
            }
        }

        public void RenderActiveWindows(IUiCommands uiCommands)
        {
        }

        // Runs tracing sessions until disposed, starting a new session every ReconnectInterval (or immediately when the user clicks)
        // whenever the session ends or fails.
        private async Task RunAsync()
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
                        await RunSessionAsync(attemptTokenSource.Token, () =>
                        {
                            // Limit setup time, but allow a started session to run indefinitely.
                            attemptTokenSource.CancelAfter(Timeout.InfiniteTimeSpan);
                            _connectionState = ConnectionState.Connected;
                        });
                        _connectionError = "The Perfetto tracing session ended.";
                    }
                    catch (OperationCanceledException) when (!_tokenSource.IsCancellationRequested)
                    {
                        _connectionError = $"Starting the Perfetto session timed out after {ConnectionTimeout.TotalSeconds} seconds.";
                    }
                    catch (Exception ex) when (!_tokenSource.IsCancellationRequested)
                    {
                        // This can happen if the ADB server is killed, the device is unplugged or the trace config is rejected.
                        _connectionError = $"Perfetto session failed:\n\n{ex.Message}";
                    }
                    finally
                    {
                        _lostChunksFromPreviousSessions += _lostChunksFromCurrentSession;
                        _lostChunksFromCurrentSession = 0;
                    }

                    // Discard a click that raced with the previous wait ending.
                    _reconnectRequested.Wait(0);
                    _connectionState = ConnectionState.WaitingToReconnect;
                    await _reconnectRequested.WaitAsync(ReconnectInterval, _tokenSource.Token);
                }
            }
            catch (Exception) when (_tokenSource.IsCancellationRequested)
            {
                // Trace source is being disposed because the user is closing us.
            }
        }

        private async Task RunSessionAsync(CancellationToken cancellationToken, Action onStarted)
        {
            using Stream stream = await _adbClient.OpenLocalSocketAsync(_device, ConsumerSocketPath, cancellationToken);
            using var client = await PerfettoConsumerClient.ConnectAsync(stream, cancellationToken);

            // Each session has its own packet sequences and clocks, so state can't be shared between sessions.
            var processor = new PerfettoPacketProcessor();

            // Like logcat windows, name app UIDs by their packages if the config doesn't get them with android.packages_list.
            if (!_traceConfig.DataSources.Any(dataSource => dataSource.Config?.Name == "android.packages_list"))
            {
                try
                {
                    processor.AddPackages(await _adbClient.ListPackagesAsync(_device, cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // App UIDs are shown without package names.
                }
            }

            // The service only replies to EnableTracing once the session ends (including if the config is rejected).
            Task<EnableTracingResponse> sessionEndedTask = client.EnableTracingAsync(_traceConfig, cancellationToken);
            onStarted();

            for (int cycle = 1; !sessionEndedTask.IsCompleted; cycle++)
            {
                await Task.WhenAny(Task.Delay(ReadInterval, cancellationToken), sessionEndedTask);
                cancellationToken.ThrowIfCancellationRequested();

                if (sessionEndedTask.IsCompleted)
                {
                    // Surface the reason the session ended (e.g. the config was rejected) before reading any remaining data.
                    EnableTracingResponse response = await sessionEndedTask;
                    if (!string.IsNullOrEmpty(response.Error))
                    {
                        throw new PerfettoIpcException(response.Error);
                    }
                }
                else
                {
                    try
                    {
                        // Flushing commits data that producers are still holding so it can be read.
                        await client.FlushAsync(FlushTimeoutMs, cancellationToken);
                    }
                    catch (PerfettoIpcException)
                    {
                        // Some producer didn't flush in time. Whatever data was committed can still be read.
                    }
                }

                // Buffers remain readable after the session ends, until they are freed.
                foreach (var packet in await client.ReadBuffersAsync(cancellationToken, processor.OnMalformedPacket))
                {
                    processor.ProcessPacket(packet);
                }

                // Older tracing services may not emit the service events needed to know when records can be sorted. Fall back to
                // sorting each read independently.
                AddRecords(processor.HasSeenReadBuffersCompleted ? processor.TakeReadyRecords(cancellationToken) : processor.TakeRecords(cancellationToken));

                if (cycle % CyclesPerTraceStatsUpdate == 0 && !sessionEndedTask.IsCompleted)
                {
                    TraceStats traceStats = await client.GetTraceStatsAsync(cancellationToken);
                    _lostChunksFromCurrentSession = (int)traceStats.BufferStats.Sum(b => (long)(b.ChunksOverwritten + b.ChunksDiscarded));
                }
            }

            AddRecords(processor.TakeRecords(cancellationToken));
        }

        private void AddRecords(List<PerfettoRecord> records)
        {
            if (records.Count == 0 || IsPaused)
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
        }
    }
}
