using System.Globalization;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    /// <summary>
    /// Converts TrackEvent debug annotations to display strings, following trace_processor's DebugAnnotationParser.
    /// </summary>
    internal static class DebugAnnotationFormatter
    {
        private const int MaxNestingDepth = 32;

        private static readonly Lazy<Dictionary<string, MessageDescriptor>> s_knownMessageTypes = new(() =>
        {
            var types = new Dictionary<string, MessageDescriptor>(StringComparer.Ordinal);
            void Add(IEnumerable<MessageDescriptor> descriptors)
            {
                foreach (var descriptor in descriptors)
                {
                    types[descriptor.FullName] = descriptor;
                    Add(descriptor.NestedTypes);
                }
            }
            Add(PerfettoTraceReflection.Descriptor.MessageTypes);
            return types;
        });

        public static string GetName(DebugAnnotation annotation, PacketSequenceState sequenceState)
            => annotation.NameFieldCase switch
            {
                DebugAnnotation.NameFieldOneofCase.NameIid => sequenceState.GetDebugAnnotationName(annotation.NameIid),
                DebugAnnotation.NameFieldOneofCase.Name => annotation.Name,
                _ => "???",
            };

        public static string GetValue(DebugAnnotation annotation, PacketSequenceState sequenceState)
        {
            var sb = new StringBuilder();
            AppendValue(sb, annotation, sequenceState, 0);
            return sb.ToString();
        }

        private static void AppendValue(StringBuilder sb, DebugAnnotation annotation, PacketSequenceState sequenceState, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                sb.Append("...");
                return;
            }

            switch (annotation.ValueCase)
            {
                case DebugAnnotation.ValueOneofCase.BoolValue:
                    sb.Append(annotation.BoolValue ? "true" : "false");
                    return;
                case DebugAnnotation.ValueOneofCase.UintValue:
                    sb.Append(annotation.UintValue.ToString(CultureInfo.InvariantCulture));
                    return;
                case DebugAnnotation.ValueOneofCase.IntValue:
                    sb.Append(annotation.IntValue.ToString(CultureInfo.InvariantCulture));
                    return;
                case DebugAnnotation.ValueOneofCase.DoubleValue:
                    sb.Append(annotation.DoubleValue.ToString(CultureInfo.InvariantCulture));
                    return;
                case DebugAnnotation.ValueOneofCase.StringValue:
                    sb.Append(annotation.StringValue);
                    return;
                case DebugAnnotation.ValueOneofCase.StringValueIid:
                    sb.Append(sequenceState.GetDebugAnnotationStringValue(annotation.StringValueIid));
                    return;
                case DebugAnnotation.ValueOneofCase.PointerValue:
                    sb.Append("0x").Append(annotation.PointerValue.ToString("X", CultureInfo.InvariantCulture));
                    return;
                case DebugAnnotation.ValueOneofCase.NestedValue:
                    // This annotation type is deprecated.
                    AppendNestedValue(sb, annotation.NestedValue, depth + 1);
                    return;
                case DebugAnnotation.ValueOneofCase.LegacyJsonValue:
                    sb.Append(annotation.LegacyJsonValue);
                    return;
            }

            // Proto, dictionary and array values are not part of the value oneof.
            if (annotation.HasProtoValue)
            {
                AppendProtoValue(sb, annotation, sequenceState);
            }
            else if (annotation.DictEntries.Count > 0)
            {
                sb.Append('{');
                for (int i = 0; i < annotation.DictEntries.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(GetName(annotation.DictEntries[i], sequenceState)).Append('=');
                    AppendValue(sb, annotation.DictEntries[i], sequenceState, depth + 1);
                }
                sb.Append('}');
            }
            else if (annotation.ArrayValues.Count > 0)
            {
                sb.Append('[');
                for (int i = 0; i < annotation.ArrayValues.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    AppendValue(sb, annotation.ArrayValues[i], sequenceState, depth + 1);
                }
                sb.Append(']');
            }
        }

        private static void AppendProtoValue(StringBuilder sb, DebugAnnotation annotation, PacketSequenceState sequenceState)
        {
            string typeName = annotation.ProtoTypeDescriptorCase switch
            {
                DebugAnnotation.ProtoTypeDescriptorOneofCase.ProtoTypeName => annotation.ProtoTypeName,
                DebugAnnotation.ProtoTypeDescriptorOneofCase.ProtoTypeNameIid => sequenceState.GetDebugAnnotationValueTypeName(annotation.ProtoTypeNameIid),
                _ => null,
            };

            if (typeName != null && s_knownMessageTypes.Value.TryGetValue(typeName.TrimStart('.'), out MessageDescriptor descriptor))
            {
                try
                {
                    sb.Append(JsonFormatter.Default.Format(descriptor.Parser.ParseFrom(annotation.ProtoValue)));
                    return;
                }
                catch (InvalidProtocolBufferException)
                {
                }
            }

            sb.Append('<').Append(typeName ?? "unknown proto").Append(": ").Append(annotation.ProtoValue.Length).Append(" bytes>");
        }

        private static void AppendNestedValue(StringBuilder sb, DebugAnnotation.Types.NestedValue nestedValue, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                sb.Append("...");
            }
            else if (nestedValue.HasIntValue)
            {
                sb.Append(nestedValue.IntValue.ToString(CultureInfo.InvariantCulture));
            }
            else if (nestedValue.HasBoolValue)
            {
                sb.Append(nestedValue.BoolValue ? "true" : "false");
            }
            else if (nestedValue.HasDoubleValue)
            {
                sb.Append(nestedValue.DoubleValue.ToString(CultureInfo.InvariantCulture));
            }
            else if (nestedValue.HasStringValue)
            {
                sb.Append(nestedValue.StringValue);
            }
            else if (nestedValue.DictKeys.Count > 0)
            {
                sb.Append('{');
                for (int i = 0; i < nestedValue.DictKeys.Count && i < nestedValue.DictValues.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(nestedValue.DictKeys[i]).Append('=');
                    AppendNestedValue(sb, nestedValue.DictValues[i], depth + 1);
                }
                sb.Append('}');
            }
            else if (nestedValue.ArrayValues.Count > 0)
            {
                sb.Append('[');
                for (int i = 0; i < nestedValue.ArrayValues.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    AppendNestedValue(sb, nestedValue.ArrayValues[i], depth + 1);
                }
                sb.Append(']');
            }
        }
    }
}
