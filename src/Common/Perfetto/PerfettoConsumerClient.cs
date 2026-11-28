using System.Buffers.Binary;
using Google.Protobuf;
using Perfetto.Protos;
using Perfetto.Protos.Ipc;

namespace InstantTraceViewer.Perfetto
{
    public class PerfettoIpcException : Exception
    {
        public PerfettoIpcException(string message) : base(message) { }
        public PerfettoIpcException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// A minimal client for the Perfetto tracing service's consumer port (e.g. /dev/socket/traced_consumer on Android).
    /// The wire protocol is a sequence of frames, each a 4-byte little-endian length followed by an IPCFrame proto.
    /// See https://perfetto.dev/docs/design-docs/api-and-abi#socket-protocol
    /// </summary>
    public sealed class PerfettoConsumerClient : IDisposable
    {
        private const string ConsumerServiceName = "ConsumerPort";
        private const int MaxFrameSize = 128 * 1024 * 1024;

        private sealed class PendingRequest
        {
            public required string Name { get; init; }

            // Called on the read loop for each reply. Returns true when the request is complete.
            public required Func<IPCFrame, bool> OnFrame { get; init; }

            public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _disposeTokenSource = new();
        private readonly object _pendingRequestsLock = new();
        private readonly Dictionary<ulong, PendingRequest> _pendingRequests = new();
        private readonly Task _readLoopTask;
        private ulong _nextRequestId = 1;
        private Exception _connectionError;
        private uint _serviceId;
        private IReadOnlyDictionary<string, uint> _methodIds = new Dictionary<string, uint>();

        private PerfettoConsumerClient(Stream stream)
        {
            _stream = stream;
            _readLoopTask = Task.Run(ReadLoopAsync);
        }

        /// <summary>
        /// Binds to the consumer port over an already connected stream. The client takes ownership of the stream.
        /// </summary>
        public static async Task<PerfettoConsumerClient> ConnectAsync(Stream stream, CancellationToken cancellationToken)
        {
            var client = new PerfettoConsumerClient(stream);
            try
            {
                await client.BindAsync(cancellationToken);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Starts a tracing session. The service only replies once the session has ended (e.g. after DisableTracing,
        /// duration_ms elapsing, or an error), so the returned task completes when the session ends.
        /// </summary>
        public Task<EnableTracingResponse> EnableTracingAsync(TraceConfig traceConfig, CancellationToken cancellationToken)
            => InvokeSingleAsync("EnableTracing", new EnableTracingRequest { TraceConfig = traceConfig.ToByteString() }, EnableTracingResponse.Parser, cancellationToken);

        public Task FlushAsync(uint timeoutMs, CancellationToken cancellationToken)
            => InvokeSingleAsync("Flush", new FlushRequest { TimeoutMs = timeoutMs }, FlushResponse.Parser, cancellationToken);

        public Task DisableTracingAsync(CancellationToken cancellationToken)
            => InvokeSingleAsync("DisableTracing", new DisableTracingRequest(), DisableTracingResponse.Parser, cancellationToken);

        public Task FreeBuffersAsync(CancellationToken cancellationToken)
            => InvokeSingleAsync("FreeBuffers", new FreeBuffersRequest(), FreeBuffersResponse.Parser, cancellationToken);

        public async Task<TraceStats> GetTraceStatsAsync(CancellationToken cancellationToken)
        {
            var response = await InvokeSingleAsync("GetTraceStats", new GetTraceStatsRequest(), GetTraceStatsResponse.Parser, cancellationToken);
            return TraceStats.Parser.ParseFrom(response.TraceStats);
        }

        /// <summary>
        /// Reads (and removes) all data currently in the session's buffers. Malformed packets are skipped and reported to
        /// <paramref name="onMalformedPacket"/>.
        /// </summary>
        public async Task<List<TracePacket>> ReadBuffersAsync(CancellationToken cancellationToken, Action<Exception> onMalformedPacket = null)
        {
            var packets = new List<TracePacket>();

            // Packets may be split into multiple slices, which may span multiple replies, but packets are never interleaved.
            var packetBuffer = new MemoryStream();
            await InvokeAsync("ReadBuffers", new ReadBuffersRequest(), replyProto =>
            {
                var response = ReadBuffersResponse.Parser.ParseFrom(replyProto);
                foreach (var slice in response.Slices)
                {
                    slice.Data.WriteTo(packetBuffer);
                    if (slice.LastSliceForPacket)
                    {
                        TracePacket packet = PerfettoTraceFile.TryParsePacket(packetBuffer.GetBuffer().AsSpan(0, (int)packetBuffer.Length), onMalformedPacket);
                        if (packet != null)
                        {
                            packets.Add(packet);
                        }
                        packetBuffer.SetLength(0);
                    }
                }
            }, cancellationToken);

            return packets;
        }

        public void Dispose()
        {
            _disposeTokenSource.Cancel();
            _stream.Dispose();
            FailAllPendingRequests(new ObjectDisposedException(nameof(PerfettoConsumerClient)));
        }

        private async Task BindAsync(CancellationToken cancellationToken)
        {
            IPCFrame.Types.BindServiceReply bindReply = null;
            await SendRequestAsync("BindService",
                requestId => new IPCFrame { RequestId = requestId, MsgBindService = new IPCFrame.Types.BindService { ServiceName = ConsumerServiceName } },
                frame =>
                {
                    if (frame.MsgCase != IPCFrame.MsgOneofCase.MsgBindServiceReply)
                    {
                        throw new PerfettoIpcException($"Unexpected reply to BindService: {frame.MsgCase}");
                    }
                    bindReply = frame.MsgBindServiceReply;
                    return true;
                },
                cancellationToken);

            if (!bindReply.Success)
            {
                throw new PerfettoIpcException($"Failed to bind to the Perfetto {ConsumerServiceName} service.");
            }

            _serviceId = bindReply.ServiceId;
            _methodIds = bindReply.Methods.ToDictionary(m => m.Name, m => m.Id);
        }

        private async Task<TResponse> InvokeSingleAsync<TResponse>(string method, IMessage args, MessageParser<TResponse> parser, CancellationToken cancellationToken)
            where TResponse : IMessage<TResponse>
        {
            TResponse response = default;
            await InvokeAsync(method, args, replyProto => response = parser.ParseFrom(replyProto), cancellationToken);
            return response;
        }

        private Task InvokeAsync(string method, IMessage args, Action<ByteString> onReply, CancellationToken cancellationToken)
        {
            if (!_methodIds.TryGetValue(method, out uint methodId))
            {
                throw new PerfettoIpcException($"The Perfetto {ConsumerServiceName} service does not support {method}.");
            }

            return SendRequestAsync(method,
                requestId => new IPCFrame
                {
                    RequestId = requestId,
                    MsgInvokeMethod = new IPCFrame.Types.InvokeMethod { ServiceId = _serviceId, MethodId = methodId, ArgsProto = args.ToByteString() },
                },
                frame =>
                {
                    if (frame.MsgCase != IPCFrame.MsgOneofCase.MsgInvokeMethodReply)
                    {
                        throw new PerfettoIpcException($"Unexpected reply to {method}: {frame.MsgCase}");
                    }
                    if (!frame.MsgInvokeMethodReply.Success)
                    {
                        throw new PerfettoIpcException($"Perfetto {method} request failed.");
                    }

                    onReply(frame.MsgInvokeMethodReply.ReplyProto);
                    return !frame.MsgInvokeMethodReply.HasMore;
                },
                cancellationToken);
        }

        private async Task SendRequestAsync(string name, Func<ulong, IPCFrame> createFrame, Func<IPCFrame, bool> onFrame, CancellationToken cancellationToken)
        {
            var pendingRequest = new PendingRequest { Name = name, OnFrame = onFrame };
            ulong requestId;
            lock (_pendingRequestsLock)
            {
                if (_connectionError != null)
                {
                    throw new PerfettoIpcException("The connection to the Perfetto service is closed.", _connectionError);
                }

                requestId = _nextRequestId++;
                _pendingRequests.Add(requestId, pendingRequest);
            }

            using (cancellationToken.Register(() => pendingRequest.Completion.TrySetCanceled(cancellationToken)))
            {
                try
                {
                    await WriteFrameAsync(createFrame(requestId), cancellationToken);
                    await pendingRequest.Completion.Task;
                }
                finally
                {
                    lock (_pendingRequestsLock)
                    {
                        _pendingRequests.Remove(requestId);
                    }
                }
            }
        }

        private async Task WriteFrameAsync(IPCFrame frame, CancellationToken cancellationToken)
        {
            byte[] frameBytes = new byte[4 + frame.CalculateSize()];
            BinaryPrimitives.WriteInt32LittleEndian(frameBytes, frameBytes.Length - 4);
            frame.WriteTo(frameBytes.AsSpan(4));

            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _stream.WriteAsync(frameBytes, cancellationToken);
                await _stream.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync()
        {
            var cancellationToken = _disposeTokenSource.Token;
            var header = new byte[4];
            try
            {
                while (true)
                {
                    await _stream.ReadExactlyAsync(header, cancellationToken);
                    int frameSize = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (frameSize < 0 || frameSize > MaxFrameSize)
                    {
                        throw new PerfettoIpcException($"Invalid Perfetto IPC frame size {frameSize}.");
                    }

                    var frameBytes = new byte[frameSize];
                    await _stream.ReadExactlyAsync(frameBytes, cancellationToken);
                    DispatchFrame(IPCFrame.Parser.ParseFrom(frameBytes));
                }
            }
            catch (Exception ex)
            {
                FailAllPendingRequests(ex is EndOfStreamException ? new PerfettoIpcException("The Perfetto service closed the connection.", ex) : ex);
            }
        }

        private void DispatchFrame(IPCFrame frame)
        {
            PendingRequest pendingRequest;
            lock (_pendingRequestsLock)
            {
                if (!_pendingRequests.TryGetValue(frame.RequestId, out pendingRequest))
                {
                    return; // The request was canceled.
                }
            }

            try
            {
                if (frame.MsgCase == IPCFrame.MsgOneofCase.MsgRequestError)
                {
                    throw new PerfettoIpcException($"Perfetto {pendingRequest.Name} request failed: {frame.MsgRequestError.Error}");
                }

                if (pendingRequest.OnFrame(frame))
                {
                    pendingRequest.Completion.TrySetResult();
                }
            }
            catch (Exception ex)
            {
                pendingRequest.Completion.TrySetException(ex);
            }
        }

        private void FailAllPendingRequests(Exception exception)
        {
            List<PendingRequest> pendingRequests;
            lock (_pendingRequestsLock)
            {
                _connectionError ??= exception;
                pendingRequests = _pendingRequests.Values.ToList();
            }

            foreach (var pendingRequest in pendingRequests)
            {
                pendingRequest.Completion.TrySetException(exception);
            }
        }
    }
}
