using System.Collections;
using System.Globalization;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace InstantTraceViewer.Perfetto
{
    public class ProtobufTextFormatException : Exception
    {
        public ProtobufTextFormatException(string message) : base(message) { }
    }

    /// <summary>
    /// Parses the protobuf text format (e.g. Perfetto .pbtx trace configs), which Google.Protobuf for C# does not support.
    /// Extensions, Any expansion and map fields are not supported.
    /// See https://protobuf.dev/reference/protobuf/textformat-spec/
    /// </summary>
    public class ProtobufTextFormatParser
    {
        private readonly string _text;
        private int _position;
        private int _line = 1;

        private ProtobufTextFormatParser(string text)
        {
            _text = text;
        }

        public static T Parse<T>(string text) where T : IMessage<T>, new()
        {
            var message = new T();
            new ProtobufTextFormatParser(text).ParseFields(message, closingToken: null);
            return message;
        }

        private void ParseFields(IMessage message, string closingToken)
        {
            MessageDescriptor descriptor = message.Descriptor;
            while (true)
            {
                SkipWhitespaceAndComments();
                if (_position >= _text.Length)
                {
                    if (closingToken != null)
                    {
                        throw Error($"Expected '{closingToken}' but reached the end of the text");
                    }
                    return;
                }

                if (closingToken != null && TryConsume(closingToken))
                {
                    return;
                }

                int fieldLine = _line;
                string fieldName = ReadIdentifier();
                FieldDescriptor field = descriptor.FindFieldByName(fieldName)
                    ?? throw new ProtobufTextFormatException($"Line {fieldLine}: '{descriptor.Name}' has no field named '{fieldName}'.");
                if (field.IsMap)
                {
                    throw new ProtobufTextFormatException($"Line {fieldLine}: Map field '{fieldName}' is not supported.");
                }

                bool isMessage = field.FieldType == FieldType.Message || field.FieldType == FieldType.Group;
                bool hasColon = TryConsume(":");
                if (!isMessage && !hasColon)
                {
                    throw Error($"Expected ':' after '{fieldName}'");
                }

                if (TryConsume("["))
                {
                    if (!field.IsRepeated)
                    {
                        throw new ProtobufTextFormatException($"Line {fieldLine}: '{fieldName}' is not a repeated field.");
                    }

                    if (!TryConsume("]"))
                    {
                        do
                        {
                            ParseFieldValue(message, field);
                        }
                        while (TryConsume(","));
                        Expect("]");
                    }
                }
                else
                {
                    ParseFieldValue(message, field);
                }

                // Fields may optionally be separated by ',' or ';'.
                if (!TryConsume(";"))
                {
                    TryConsume(",");
                }
            }
        }

        private void ParseFieldValue(IMessage message, FieldDescriptor field)
        {
            if (field.FieldType == FieldType.Message || field.FieldType == FieldType.Group)
            {
                string closingToken = TryConsume("{") ? "}" : TryConsume("<") ? ">" : throw Error($"Expected '{{' for message field '{field.Name}'");

                IMessage subMessage;
                if (field.IsRepeated)
                {
                    subMessage = field.MessageType.Parser.ParseFrom(ByteString.Empty);
                    ((IList)field.Accessor.GetValue(message)).Add(subMessage);
                }
                else
                {
                    // A singular message field that appears more than once is merged.
                    subMessage = (IMessage)field.Accessor.GetValue(message);
                    if (subMessage == null)
                    {
                        subMessage = field.MessageType.Parser.ParseFrom(ByteString.Empty);
                        field.Accessor.SetValue(message, subMessage);
                    }
                }

                ParseFields(subMessage, closingToken);
                return;
            }

            object value = ParseScalar(field);
            if (field.IsRepeated)
            {
                ((IList)field.Accessor.GetValue(message)).Add(value);
            }
            else
            {
                field.Accessor.SetValue(message, value);
            }
        }

        private object ParseScalar(FieldDescriptor field)
        {
            SkipWhitespaceAndComments();
            int valueLine = _line;
            try
            {
                switch (field.FieldType)
                {
                    case FieldType.String:
                        return Encoding.UTF8.GetString(ReadStrings());
                    case FieldType.Bytes:
                        return ByteString.CopyFrom(ReadStrings());
                    case FieldType.Bool:
                        return ReadToken() switch
                        {
                            "true" or "True" or "t" or "1" => true,
                            "false" or "False" or "f" or "0" => false,
                            var token => throw Error($"Invalid bool value '{token}'"),
                        };
                    case FieldType.Enum:
                        {
                            string token = ReadToken();
                            int number;
                            if (IsNumberStart(token[0]))
                            {
                                number = checked((int)ParseInteger(token));
                            }
                            else
                            {
                                number = field.EnumType.FindValueByName(token)?.Number
                                    ?? throw Error($"'{token}' is not a value of enum '{field.EnumType.Name}'");
                            }
                            return Enum.ToObject(field.EnumType.ClrType, number);
                        }
                    case FieldType.Int32:
                    case FieldType.SInt32:
                    case FieldType.SFixed32:
                        return checked((int)ParseInteger(ReadToken()));
                    case FieldType.Int64:
                    case FieldType.SInt64:
                    case FieldType.SFixed64:
                        return checked((long)ParseInteger(ReadToken()));
                    case FieldType.UInt32:
                    case FieldType.Fixed32:
                        return checked((uint)ParseInteger(ReadToken()));
                    case FieldType.UInt64:
                    case FieldType.Fixed64:
                        return checked((ulong)ParseInteger(ReadToken()));
                    case FieldType.Float:
                        return (float)ParseFloat(ReadToken());
                    case FieldType.Double:
                        return ParseFloat(ReadToken());
                    default:
                        throw Error($"Unsupported field type {field.FieldType}");
                }
            }
            catch (OverflowException)
            {
                throw new ProtobufTextFormatException($"Line {valueLine}: Value is out of range for field '{field.Name}'.");
            }
        }

        private static bool IsNumberStart(char c) => char.IsAsciiDigit(c) || c == '-' || c == '+' || c == '.';

        private Int128 ParseInteger(string token)
        {
            bool negative = token.StartsWith('-');
            string digits = negative || token.StartsWith('+') ? token[1..] : token;
            Int128 value;
            bool parsed =
                digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Int128.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) && value >= 0 :
                digits.Length > 1 && digits[0] == '0' ? TryParseOctal(digits, out value) :
                Int128.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
            if (!parsed)
            {
                throw Error($"Invalid integer '{token}'");
            }
            return negative ? -value : value;
        }

        private static bool TryParseOctal(string digits, out Int128 value)
        {
            value = 0;
            foreach (char c in digits)
            {
                if (c < '0' || c > '7')
                {
                    return false;
                }
                value = value * 8 + (c - '0');
            }
            return true;
        }

        private double ParseFloat(string token)
        {
            string lower = token.ToLowerInvariant();
            if (lower is "inf" or "infinity" or "+inf" or "+infinity") return double.PositiveInfinity;
            if (lower is "-inf" or "-infinity") return double.NegativeInfinity;
            if (lower == "nan") return double.NaN;
            if (double.TryParse(lower.TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                return value;
            }
            throw Error($"Invalid number '{token}'");
        }

        // Reads one or more adjacent quoted strings, which are concatenated.
        private byte[] ReadStrings()
        {
            var bytes = new List<byte>();
            do
            {
                ReadString(bytes);
                SkipWhitespaceAndComments();
            }
            while (_position < _text.Length && (_text[_position] == '"' || _text[_position] == '\''));
            return bytes.ToArray();
        }

        private void ReadString(List<byte> bytes)
        {
            SkipWhitespaceAndComments();
            if (_position >= _text.Length || (_text[_position] != '"' && _text[_position] != '\''))
            {
                throw Error("Expected a quoted string");
            }

            char quote = _text[_position++];
            Span<byte> utf8 = stackalloc byte[4];
            while (true)
            {
                if (_position >= _text.Length || _text[_position] == '\n')
                {
                    throw Error("Unterminated string");
                }

                char c = _text[_position++];
                if (c == quote)
                {
                    return;
                }

                if (c != '\\')
                {
                    // Encode the raw character (including surrogate pairs) as UTF-8.
                    int length = char.IsHighSurrogate(c) && _position < _text.Length
                        ? Encoding.UTF8.GetBytes([c, _text[_position++]], utf8)
                        : Encoding.UTF8.GetBytes([c], utf8);
                    bytes.AddRange(utf8[..length]);
                    continue;
                }

                if (_position >= _text.Length)
                {
                    throw Error("Unterminated string");
                }

                char escape = _text[_position++];
                switch (escape)
                {
                    case 'n': bytes.Add((byte)'\n'); break;
                    case 'r': bytes.Add((byte)'\r'); break;
                    case 't': bytes.Add((byte)'\t'); break;
                    case 'a': bytes.Add(0x07); break;
                    case 'b': bytes.Add(0x08); break;
                    case 'f': bytes.Add(0x0C); break;
                    case 'v': bytes.Add(0x0B); break;
                    case '\\': case '\'': case '"': case '?': bytes.Add((byte)escape); break;
                    case 'x':
                        bytes.Add((byte)ReadEscapeDigits(16, maxDigits: 2));
                        break;
                    case 'u':
                    case 'U':
                        {
                            int codePoint = ReadEscapeDigits(16, maxDigits: escape == 'u' ? 4 : 8);
                            bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(codePoint)));
                            break;
                        }
                    default:
                        if (escape >= '0' && escape <= '7')
                        {
                            _position--;
                            bytes.Add((byte)ReadEscapeDigits(8, maxDigits: 3));
                            break;
                        }
                        throw Error($"Invalid escape sequence '\\{escape}'");
                }
            }
        }

        private int ReadEscapeDigits(int radix, int maxDigits)
        {
            int value = 0, digitCount = 0;
            while (digitCount < maxDigits && _position < _text.Length)
            {
                int digit = HexDigitValue(_text[_position]);
                if (digit < 0 || digit >= radix)
                {
                    break;
                }
                value = value * radix + digit;
                _position++;
                digitCount++;
            }

            if (digitCount == 0)
            {
                throw Error("Invalid escape sequence");
            }
            return value;
        }

        private static int HexDigitValue(char c)
            => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

        private string ReadIdentifier()
        {
            string token = ReadToken();
            if (!char.IsAsciiLetter(token[0]) && token[0] != '_')
            {
                throw Error($"Expected a field name but found '{token}'");
            }
            return token;
        }

        // Reads an identifier or number token.
        private string ReadToken()
        {
            SkipWhitespaceAndComments();
            int start = _position;
            while (_position < _text.Length && (char.IsAsciiLetterOrDigit(_text[_position]) || _text[_position] is '_' or '.' or '-' or '+'))
            {
                _position++;
            }

            if (start == _position)
            {
                throw Error(_position < _text.Length ? $"Unexpected '{_text[_position]}'" : "Unexpected end of text");
            }
            return _text[start.._position];
        }

        private bool TryConsume(string token)
        {
            SkipWhitespaceAndComments();
            if (string.CompareOrdinal(_text, _position, token, 0, token.Length) == 0)
            {
                _position += token.Length;
                return true;
            }
            return false;
        }

        private void Expect(string token)
        {
            if (!TryConsume(token))
            {
                throw Error($"Expected '{token}'");
            }
        }

        private void SkipWhitespaceAndComments()
        {
            while (_position < _text.Length)
            {
                char c = _text[_position];
                if (c == '\n')
                {
                    _line++;
                    _position++;
                }
                else if (char.IsWhiteSpace(c))
                {
                    _position++;
                }
                else if (c == '#')
                {
                    while (_position < _text.Length && _text[_position] != '\n')
                    {
                        _position++;
                    }
                }
                else
                {
                    return;
                }
            }
        }

        private ProtobufTextFormatException Error(string message) => new ProtobufTextFormatException($"Line {_line}: {message}.");
    }
}
