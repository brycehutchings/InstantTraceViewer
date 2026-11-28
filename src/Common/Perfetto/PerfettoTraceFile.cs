using System.IO.Compression;
using Google.Protobuf;
using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Reads Perfetto trace files: a serialized Trace message (a sequence of TracePacket fields), optionally gzipped.
    /// </summary>
    public static class PerfettoTraceFile
    {
        /// <summary>
        /// Returns a stream of the uncompressed trace. Gzip-compressed traces are detected by their magic number rather than
        /// relying on the file extension. Disposing the returned stream does not dispose <paramref name="stream"/>.
        /// </summary>
        public static Stream OpenTraceStream(Stream stream)
        {
            Span<byte> magic = stackalloc byte[2];
            int read = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            return read == 2 && magic[0] == 0x1F && magic[1] == 0x8B
                ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true)
                : new BufferedStream(new NonDisposingStream(stream));
        }

        /// <summary>
        /// Reads the TracePackets of a serialized Trace message one at a time. Packets that can't be parsed are skipped and
        /// reported to <paramref name="onMalformedPacket"/>, like trace_processor does. Errors in the framing of packets
        /// themselves (e.g. a truncated file) throw since nothing after them can be read.
        /// </summary>
        public static IEnumerable<TracePacket> ReadPackets(Stream stream, Action<Exception> onMalformedPacket = null)
        {
            using var input = new CodedInputStream(stream, leaveOpen: true);
            uint packetTag = WireFormat.MakeTag(Trace.PacketFieldNumber, WireFormat.WireType.LengthDelimited);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                if (tag != packetTag)
                {
                    input.SkipLastField();
                    continue;
                }

                TracePacket packet = TryParsePacket(input.ReadBytes().Span, onMalformedPacket);
                if (packet != null)
                {
                    yield return packet;
                }
            }
        }

        /// <summary>
        /// Parses a serialized TracePacket, tolerating invalid UTF-8 in string fields. Returns null if the packet is malformed.
        /// </summary>
        public static TracePacket TryParsePacket(ReadOnlySpan<byte> data, Action<Exception> onMalformedPacket = null)
        {
            try
            {
                return TracePacket.Parser.ParseFrom(data);
            }
            catch (InvalidProtocolBufferException ex)
            {
                try
                {
                    return TracePacket.Parser.ParseFrom(ProtobufUtf8Sanitizer.Sanitize(data, TracePacket.Descriptor));
                }
                catch (Exception sanitizeException) when (sanitizeException is InvalidProtocolBufferException or InvalidDataException)
                {
                    onMalformedPacket?.Invoke(ex);
                    return null;
                }
            }
        }

        private sealed class NonDisposingStream(Stream inner) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => inner.Read(buffer);
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
