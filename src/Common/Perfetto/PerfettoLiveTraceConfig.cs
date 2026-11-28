using Perfetto.Protos;

namespace InstantTraceViewer.Perfetto
{
    public static class PerfettoLiveTraceConfig
    {
        /// <summary>
        /// Returns a copy of <paramref name="traceConfig"/> adjusted for live streaming over the consumer port, along with
        /// descriptions of the adjustments made. The tracing service refuses to read buffers over IPC for write_into_file
        /// sessions, so file output settings are removed. The duration is removed so the session runs until it is closed.
        /// </summary>
        public static (TraceConfig TraceConfig, IReadOnlyList<string> Adjustments) Prepare(TraceConfig traceConfig)
        {
            TraceConfig liveConfig = traceConfig.Clone();
            List<string> adjustments = new();

            void Remove(string fieldName, bool hasValue, object value, Action clear)
            {
                if (hasValue)
                {
                    adjustments.Add($"Removed {fieldName}: {value}");
                    clear();
                }
            }

            Remove("write_into_file", liveConfig.HasWriteIntoFile, liveConfig.WriteIntoFile, liveConfig.ClearWriteIntoFile);
            Remove("file_write_period_ms", liveConfig.HasFileWritePeriodMs, liveConfig.FileWritePeriodMs, liveConfig.ClearFileWritePeriodMs);
            Remove("max_file_size_bytes", liveConfig.HasMaxFileSizeBytes, liveConfig.MaxFileSizeBytes, liveConfig.ClearMaxFileSizeBytes);
            Remove("output_path", liveConfig.HasOutputPath, liveConfig.OutputPath, liveConfig.ClearOutputPath);
            Remove("duration_ms", liveConfig.HasDurationMs, liveConfig.DurationMs, liveConfig.ClearDurationMs);

            return (liveConfig, adjustments);
        }
    }
}
