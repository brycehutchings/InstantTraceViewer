using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using InstantTraceViewer.Perfetto;
using Perfetto.Protos;
using Perfetto.Protos.Ipc;

namespace UnitTests
{
    [TestClass]
    public class PerfettoConsumerClientTests
    {
        // A scripted stand-in for the tracing service's consumer port.
        private sealed class FakeTracingService : IDisposable
        {
            private static readonly string[] MethodNames = ["EnableTracing", "DisableTracing", "ReadBuffers", "FreeBuffers", "Flush", "GetTraceStats"];

            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private TcpClient _serverClient;
            private NetworkStream _serverStream;

            public uint MethodId(string name) => (uint)Array.IndexOf(MethodNames, name) + 1;

            public async Task<PerfettoConsumerClient> ConnectClientAsync()
            {
                _listener.Start();
                var clientSocket = new TcpClient();
                await clientSocket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
                _serverClient = await _listener.AcceptTcpClientAsync();
                _serverStream = _serverClient.GetStream();

                Task<PerfettoConsumerClient> connectTask = PerfettoConsumerClient.ConnectAsync(clientSocket.GetStream(), CancellationToken.None);
                IPCFrame bind = await ReadFrameAsync();
                Assert.AreEqual("ConsumerPort", bind.MsgBindService.ServiceName);
                var reply = new IPCFrame.Types.BindServiceReply { Success = true, ServiceId = 42 };
                for (int i = 0; i < MethodNames.Length; i++)
                {
                    reply.Methods.Add(new IPCFrame.Types.BindServiceReply.Types.MethodInfo { Id = (uint)i + 1, Name = MethodNames[i] });
                }
                await WriteFrameAsync(new IPCFrame { RequestId = bind.RequestId, MsgBindServiceReply = reply });
                return await connectTask;
            }

            public async Task<IPCFrame> ReadFrameAsync()
            {
                var header = new byte[4];
                await _serverStream.ReadExactlyAsync(header);
                var frameBytes = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
                await _serverStream.ReadExactlyAsync(frameBytes);
                return IPCFrame.Parser.ParseFrom(frameBytes);
            }

            public async Task WriteFrameAsync(IPCFrame frame)
            {
                byte[] frameBytes = frame.ToByteArray();
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, frameBytes.Length);
                await _serverStream.WriteAsync(header);
                await _serverStream.WriteAsync(frameBytes);
            }

            public Task ReplyAsync(IPCFrame request, IMessage reply, bool hasMore = false, bool success = true)
                => WriteFrameAsync(new IPCFrame
                {
                    RequestId = request.RequestId,
                    MsgInvokeMethodReply = new IPCFrame.Types.InvokeMethodReply { Success = success, HasMore = hasMore, ReplyProto = reply.ToByteString() },
                });

            public void Dispose()
            {
                _serverClient?.Dispose();
                _listener.Stop();
            }
        }

        [TestMethod]
        public async Task ReadBuffersReassemblesPacketsSplitAcrossSlicesAndReplies()
        {
            using var service = new FakeTracingService();
            using var client = await service.ConnectClientAsync();

            byte[] first = new TracePacket { Timestamp = 1, TrackEvent = new TrackEvent { Name = "First" } }.ToByteArray();
            byte[] second = new TracePacket { Timestamp = 2, TrackEvent = new TrackEvent { Name = "Second" } }.ToByteArray();

            Task<List<TracePacket>> readTask = client.ReadBuffersAsync(CancellationToken.None);
            IPCFrame request = await service.ReadFrameAsync();
            Assert.AreEqual(service.MethodId("ReadBuffers"), request.MsgInvokeMethod.MethodId);
            Assert.AreEqual(42u, request.MsgInvokeMethod.ServiceId);

            await service.ReplyAsync(request, new ReadBuffersResponse
            {
                Slices = { new ReadBuffersResponse.Types.Slice { Data = ByteString.CopyFrom(first, 0, 3) } },
            }, hasMore: true);
            await service.ReplyAsync(request, new ReadBuffersResponse
            {
                Slices =
                {
                    new ReadBuffersResponse.Types.Slice { Data = ByteString.CopyFrom(first, 3, first.Length - 3), LastSliceForPacket = true },
                    new ReadBuffersResponse.Types.Slice { Data = ByteString.CopyFrom(second), LastSliceForPacket = true },
                },
            });

            var packets = await readTask;
            CollectionAssert.AreEqual(new[] { "First", "Second" }, packets.Select(p => p.TrackEvent.Name).ToArray());
        }

        [TestMethod]
        public async Task EnableTracingCompletesWhenSessionEndsWhileOtherRequestsProceed()
        {
            using var service = new FakeTracingService();
            using var client = await service.ConnectClientAsync();

            var config = new TraceConfig { DurationMs = 1234 };
            Task<EnableTracingResponse> enableTask = client.EnableTracingAsync(config, CancellationToken.None);
            IPCFrame enableRequest = await service.ReadFrameAsync();
            Assert.AreEqual(1234u, TraceConfig.Parser.ParseFrom(EnableTracingRequest.Parser.ParseFrom(enableRequest.MsgInvokeMethod.ArgsProto).TraceConfig).DurationMs);

            Task flushTask = client.FlushAsync(5000, CancellationToken.None);
            IPCFrame flushRequest = await service.ReadFrameAsync();
            Assert.AreEqual(5000u, FlushRequest.Parser.ParseFrom(flushRequest.MsgInvokeMethod.ArgsProto).TimeoutMs);
            await service.ReplyAsync(flushRequest, new FlushResponse());
            await flushTask;
            Assert.IsFalse(enableTask.IsCompleted, "EnableTracing only completes when the session ends.");

            await service.ReplyAsync(enableRequest, new EnableTracingResponse { Disabled = true });
            Assert.IsTrue((await enableTask).Disabled);
        }

        [TestMethod]
        public async Task FailedReplyThrows()
        {
            using var service = new FakeTracingService();
            using var client = await service.ConnectClientAsync();

            Task disableTask = client.DisableTracingAsync(CancellationToken.None);
            await service.ReplyAsync(await service.ReadFrameAsync(), new DisableTracingResponse(), success: false);

            await Assert.ThrowsExactlyAsync<PerfettoIpcException>(() => disableTask);
        }
    }
}
