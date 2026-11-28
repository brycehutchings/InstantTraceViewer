using System.Text;
using Google.Protobuf.Reflection;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Replaces invalid UTF-8 in string fields of a serialized protobuf message. Google.Protobuf rejects such messages, but
    /// Perfetto traces can contain them (e.g. truncated log messages) and trace_processor accepts them.
    /// The message is walked using its descriptor; unknown fields and non-string fields are copied unchanged.
    /// </summary>
    internal static class ProtobufUtf8Sanitizer
    {
        private const int MaxDepth = 100;

        public static byte[] Sanitize(ReadOnlySpan<byte> data, MessageDescriptor descriptor)
        {
            var output = new MemoryStream(data.Length);
            SanitizeMessage(data, descriptor, output, 0);
            return output.ToArray();
        }

        private static void SanitizeMessage(ReadOnlySpan<byte> data, MessageDescriptor descriptor, MemoryStream output, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("Protobuf message is nested too deeply.");
            }

            int position = 0;
            while (position < data.Length)
            {
                int fieldStart = position;
                ulong tag = ReadVarint(data, ref position);
                int fieldNumber = (int)(tag >> 3);
                switch ((int)(tag & 7))
                {
                    case 0: // Varint
                        ReadVarint(data, ref position);
                        output.Write(data[fieldStart..position]);
                        break;
                    case 1: // Fixed64
                        Advance(data, ref position, 8);
                        output.Write(data[fieldStart..position]);
                        break;
                    case 5: // Fixed32
                        Advance(data, ref position, 4);
                        output.Write(data[fieldStart..position]);
                        break;
                    case 3: // Start group (copied unchanged)
                        SkipGroup(data, ref position, fieldNumber, 0);
                        output.Write(data[fieldStart..position]);
                        break;
                    case 2: // Length-delimited
                        {
                            ulong length = ReadVarint(data, ref position);
                            if (length > (ulong)(data.Length - position))
                            {
                                throw new InvalidDataException("Protobuf field length exceeds the message.");
                            }

                            ReadOnlySpan<byte> payload = data.Slice(position, (int)length);
                            position += (int)length;

                            FieldDescriptor field = descriptor?.FindFieldByNumber(fieldNumber);
                            if (field?.FieldType == FieldType.String)
                            {
                                WriteLengthDelimited(output, tag, Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload)));
                            }
                            else if (field?.FieldType == FieldType.Message)
                            {
                                var nested = new MemoryStream(payload.Length);
                                SanitizeMessage(payload, field.MessageType, nested, depth + 1);
                                WriteLengthDelimited(output, tag, nested.ToArray());
                            }
                            else
                            {
                                output.Write(data[fieldStart..position]);
                            }
                            break;
                        }
                    default:
                        throw new InvalidDataException($"Invalid protobuf wire type in tag {tag}.");
                }
            }
        }

        private static void SkipGroup(ReadOnlySpan<byte> data, ref int position, int groupFieldNumber, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("Protobuf group is nested too deeply.");
            }

            while (true)
            {
                ulong tag = ReadVarint(data, ref position);
                switch ((int)(tag & 7))
                {
                    case 0: ReadVarint(data, ref position); break;
                    case 1: Advance(data, ref position, 8); break;
                    case 5: Advance(data, ref position, 4); break;
                    case 2:
                        ulong length = ReadVarint(data, ref position);
                        if (length > (ulong)(data.Length - position))
                        {
                            throw new InvalidDataException("Protobuf field length exceeds the message.");
                        }
                        position += (int)length;
                        break;
                    case 3: SkipGroup(data, ref position, (int)(tag >> 3), depth + 1); break;
                    case 4:
                        if ((int)(tag >> 3) != groupFieldNumber)
                        {
                            throw new InvalidDataException("Mismatched protobuf end group.");
                        }
                        return;
                    default: throw new InvalidDataException($"Invalid protobuf wire type in tag {tag}.");
                }
            }
        }

        private static void Advance(ReadOnlySpan<byte> data, ref int position, int count)
        {
            if (count > data.Length - position)
            {
                throw new InvalidDataException("Protobuf field exceeds the message.");
            }
            position += count;
        }

        private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int position)
        {
            ulong result = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (position >= data.Length)
                {
                    throw new InvalidDataException("Truncated protobuf varint.");
                }

                byte b = data[position++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }
            }
            throw new InvalidDataException("Malformed protobuf varint.");
        }

        private static void WriteLengthDelimited(MemoryStream output, ulong tag, byte[] payload)
        {
            WriteVarint(output, tag);
            WriteVarint(output, (ulong)payload.Length);
            output.Write(payload);
        }

        private static void WriteVarint(MemoryStream output, ulong value)
        {
            while (value >= 0x80)
            {
                output.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            output.WriteByte((byte)value);
        }
    }
}
