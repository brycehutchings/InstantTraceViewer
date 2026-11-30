using InstantTraceViewer.Perfetto;
using Perfetto.Protos;

namespace UnitTests
{
    [TestClass]
    public class ProtobufTextFormatParserTests
    {
        [TestMethod]
        public void ParsesTextFormatSyntaxVariants()
        {
            var config = ProtobufTextFormatParser.Parse<TraceConfig>("""
                # A comment
                duration_ms: 0x10;
                buffers < size_kb: 1, fill_policy: 2 >
                buffers: { size_kb: 2 fill_policy: RING_BUFFER }
                data_sources {
                  config {
                    name: "linux" '.ftrace'  # Adjacent strings are concatenated.
                    ftrace_config { ftrace_events: ["a/b", "c\x2Fd\n"] buffer_size_kb: 017 }
                  }
                }
                """);

            Assert.AreEqual(16u, config.DurationMs);
            Assert.AreEqual(TraceConfig.Types.BufferConfig.Types.FillPolicy.Discard, config.Buffers[0].FillPolicy);
            Assert.AreEqual(2u, config.Buffers[1].SizeKb);
            Assert.AreEqual(TraceConfig.Types.BufferConfig.Types.FillPolicy.RingBuffer, config.Buffers[1].FillPolicy);
            Assert.AreEqual("linux.ftrace", config.DataSources[0].Config.Name);
            CollectionAssert.AreEqual(new[] { "a/b", "c/d\n" }, config.DataSources[0].Config.FtraceConfig.FtraceEvents.ToArray());
            Assert.AreEqual(15u, config.DataSources[0].Config.FtraceConfig.BufferSizeKb, "Leading zero is octal.");
        }

        [TestMethod]
        public void ErrorsIncludeLineNumber()
        {
            var ex = Assert.ThrowsExactly<ProtobufTextFormatException>(() => ProtobufTextFormatParser.Parse<TraceConfig>("duration_ms: 1\n\nbuffers { bogus_field: 1 }"));
            StringAssert.StartsWith(ex.Message, "Line 3:");
            StringAssert.Contains(ex.Message, "bogus_field");

            ex = Assert.ThrowsExactly<ProtobufTextFormatException>(() => ProtobufTextFormatParser.Parse<TraceConfig>("buffers { fill_policy: NOT_A_POLICY }"));
            StringAssert.Contains(ex.Message, "NOT_A_POLICY");

            Assert.ThrowsExactly<ProtobufTextFormatException>(() => ProtobufTextFormatParser.Parse<TraceConfig>("duration_ms: 99999999999"));
            Assert.ThrowsExactly<ProtobufTextFormatException>(() => ProtobufTextFormatParser.Parse<TraceConfig>("buffers { size_kb: 1"));
        }
    }
}
