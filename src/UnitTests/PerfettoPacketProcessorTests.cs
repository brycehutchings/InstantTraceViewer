using InstantTraceViewer.Perfetto;
using Perfetto.Protos;

namespace UnitTests
{
    [TestClass]
    public class PerfettoPacketProcessorTests
    {
        // Realtime is offset from boottime by this amount in the clock snapshots below.
        private const ulong RealtimeOffset = 1_700_000_000_000_000_000;

        internal static TracePacket ClockSnapshotPacket(ulong bootTimestamp, ulong realtimeOffset = RealtimeOffset) => new TracePacket
        {
            ClockSnapshot = new ClockSnapshot
            {
                Clocks =
                {
                    new ClockSnapshot.Types.Clock { ClockId = (uint)BuiltinClock.Boottime, Timestamp = bootTimestamp },
                    new ClockSnapshot.Types.Clock { ClockId = (uint)BuiltinClock.Realtime, Timestamp = bootTimestamp + realtimeOffset },
                },
            },
        };

        internal static TracePacket SliceBeginPacket(ulong timestamp, uint sequenceId, string name, ulong trackUuid) => new TracePacket
        {
            Timestamp = timestamp,
            TrustedPacketSequenceId = sequenceId,
            TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.SliceBegin, Name = name, TrackUuid = trackUuid },
        };

        internal static TracePacket SliceEndPacket(ulong timestamp, uint sequenceId, ulong trackUuid) => new TracePacket
        {
            Timestamp = timestamp,
            TrustedPacketSequenceId = sequenceId,
            TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.SliceEnd, TrackUuid = trackUuid },
        };

        internal static TracePacket FtracePrintPacket(params (ulong Timestamp, uint Tid, string Buf)[] prints)
        {
            var bundle = new FtraceEventBundle();
            foreach (var print in prints)
            {
                bundle.Event.Add(new FtraceEvent { Timestamp = print.Timestamp, Pid = print.Tid, Print = new PrintFtraceEvent { Buf = print.Buf } });
            }
            return new TracePacket { FtraceEvents = bundle };
        }

        private static DateTime BootToDateTime(ulong bootTimestamp, ulong realtimeOffset = RealtimeOffset)
            => DateTime.UnixEpoch + TimeSpan.FromTicks((long)((bootTimestamp + realtimeOffset) / 100));

        internal static TracePacket FlushedPacket() => new TracePacket { ServiceEvent = new TracingServiceEvent { AllDataSourcesFlushed = true } };

        internal static TracePacket ReadCompletedPacket() => new TracePacket { ServiceEvent = new TracingServiceEvent { ReadTracingBuffersCompleted = true } };

        [TestMethod]
        public void ReadyRecordsFollowFlushAndReadServiceEvents()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(SliceBeginPacket(100, sequenceId: 1, "A", trackUuid: 1));
            processor.ProcessPacket(FtracePrintPacket((60, 11, "I|10|B")));
            processor.ProcessPacket(FlushedPacket());
            processor.ProcessPacket(ReadCompletedPacket());
            Assert.IsEmpty(processor.TakeReadyRecords(), "Nothing is released until two flushes have completed.");

            processor.ProcessPacket(SliceBeginPacket(50, sequenceId: 2, "C", trackUuid: 2));
            processor.ProcessPacket(FlushedPacket());
            processor.ProcessPacket(ReadCompletedPacket());
            Assert.IsEmpty(processor.TakeReadyRecords(), "The first qualifying read only establishes a release point.");

            processor.ProcessPacket(SliceBeginPacket(10, sequenceId: 3, "D", trackUuid: 3));
            processor.ProcessPacket(FlushedPacket());
            processor.ProcessPacket(FlushedPacket());
            processor.ProcessPacket(ReadCompletedPacket());
            var ready = processor.TakeReadyRecords();
            CollectionAssert.AreEqual(new[] { "C", "B", "A" }, ready.Select(r => r.Name).ToArray(), "Records before the previous release point are released sorted.");
            Assert.IsEmpty(processor.TakeReadyRecords());
            Assert.AreEqual(0, processor.LateRecordCount);

            var remaining = processor.TakeRecords();
            Assert.AreEqual("D", remaining.Single().Name);
            Assert.AreEqual(1, processor.LateRecordCount, "D is older than records already taken.");
        }

        [TestMethod]
        public void TrackEventNamesResolvedFromDescriptorsArrivingLater()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1000));
            processor.ProcessPacket(SliceBeginPacket(2000, sequenceId: 1, "Work", trackUuid: 5));
            processor.ProcessPacket(SliceEndPacket(3000, sequenceId: 1, trackUuid: 5));
            processor.ProcessPacket(new TracePacket
            {
                TrustedPacketSequenceId = 1,
                TrackDescriptor = new TrackDescriptor { Uuid = 5, Thread = new ThreadDescriptor { Pid = 10, Tid = 11, ThreadName = "worker" } },
            });
            processor.ProcessPacket(new TracePacket { ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 10, Cmdline = { "myproc" } } } } });

            var records = processor.TakeRecords();

            Assert.HasCount(2, records);
            Assert.AreEqual("Work", records[0].Name);
            Assert.AreEqual(Category.Begin, records[0].Category);
            Assert.AreEqual("Work", records[1].Name, "SliceEnd name should be inferred from the matching SliceBegin.");
            Assert.AreEqual(Category.End, records[1].Category);
            foreach (var record in records)
            {
                Assert.AreEqual(10, record.Pid);
                Assert.AreEqual(11, record.Tid);
                Assert.AreEqual("myproc", record.ProcessName);
                Assert.AreEqual("worker", record.ThreadName);
            }
            Assert.AreEqual(BootToDateTime(2000), records[0].Timestamp);
        }

        [TestMethod]
        public void TimestampsUseNearestClockSnapshot()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1000, realtimeOffset: RealtimeOffset));
            processor.ProcessPacket(ClockSnapshotPacket(1_000_000, realtimeOffset: RealtimeOffset + 500));
            processor.ProcessPacket(SliceBeginPacket(2000, sequenceId: 1, "Early", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(990_000, sequenceId: 1, "Late", trackUuid: 1));

            var records = processor.TakeRecords();

            Assert.AreEqual(BootToDateTime(2000, RealtimeOffset), records.Single(r => r.Name == "Early").Timestamp);
            Assert.AreEqual(BootToDateTime(990_000, RealtimeOffset + 500), records.Single(r => r.Name == "Late").Timestamp);
        }

        [TestMethod]
        public void AndroidLogEventsUseRealtimeAndResolveProcessNames()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1000));
            processor.ProcessPacket(new TracePacket
            {
                AndroidLog = new AndroidLogPacket
                {
                    Events =
                    {
                        new AndroidLogPacket.Types.LogEvent { LogId = AndroidLogId.LidSystem, Prio = AndroidLogPriority.PrioWarn, Pid = 10, Tid = 12, Tag = "MyTag", Message = "Hello", Timestamp = RealtimeOffset + 5000 },
                    },
                },
            });
            processor.ProcessPacket(new TracePacket { ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 10, Cmdline = { "myproc" } } } } });

            var record = processor.TakeRecords().Single();

            Assert.AreEqual(Source.LogcatSystem, record.Source);
            Assert.AreEqual(Priority.Warning, record.Priority);
            Assert.AreEqual("MyTag", record.Name);
            Assert.AreEqual("Hello", record.NamedValues.Single().Value);
            Assert.AreEqual("myproc", record.ProcessName);
            Assert.AreEqual(BootToDateTime(5000), record.Timestamp);
        }

        [TestMethod]
        public void IncrementalSequenceClockTimestampsAreAccumulated()
        {
            const uint sequenceId = 7;
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket
            {
                TrustedPacketSequenceId = sequenceId,
                SequenceFlags = 1, // SEQ_INCREMENTAL_STATE_CLEARED
                TracePacketDefaults = new TracePacketDefaults { TimestampClockId = 64 },
            });
            processor.ProcessPacket(new TracePacket
            {
                TrustedPacketSequenceId = sequenceId,
                ClockSnapshot = new ClockSnapshot
                {
                    Clocks =
                    {
                        new ClockSnapshot.Types.Clock { ClockId = (uint)BuiltinClock.Boottime, Timestamp = 5000 },
                        new ClockSnapshot.Types.Clock { ClockId = 64, Timestamp = 0, IsIncremental = true },
                    },
                },
            });
            processor.ProcessPacket(SliceBeginPacket(100, sequenceId, "A", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(50, sequenceId, "B", trackUuid: 1));

            // After packet loss, deltas can't be trusted, so the timestamp is unresolved (falls back to the earliest timestamp).
            var afterLoss = SliceBeginPacket(25, sequenceId, "C", trackUuid: 1);
            afterLoss.PreviousPacketDropped = true;
            processor.ProcessPacket(afterLoss);

            var records = processor.TakeRecords();

            Assert.AreEqual(BootToDateTime(5100), records.Single(r => r.Name == "A").Timestamp);
            Assert.AreEqual(BootToDateTime(5150), records.Single(r => r.Name == "B").Timestamp);
            Assert.AreEqual(BootToDateTime(5100), records.Single(r => r.Name == "C").Timestamp);
        }

        [TestMethod]
        public void FtracePrintsAreMatchedInTimestampOrderAcrossTakes()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1000));

            // The inner slice's events arrive before the outer slice begin. Sorting by timestamp is required to match them.
            processor.ProcessPacket(FtracePrintPacket((3000, 11, "B|10|Inner\n"), (4000, 11, "E|10\n")));
            processor.ProcessPacket(FtracePrintPacket((2000, 11, "B|10|Outer\n")));
            var firstTake = processor.TakeRecords();

            // The outer slice ends in a later take, so begin/end matching state must carry across takes.
            processor.ProcessPacket(FtracePrintPacket((5000, 11, "E|10\n")));
            var secondTake = processor.TakeRecords();

            CollectionAssert.AreEqual(new[] { "Outer", "Inner", "Inner" }, firstTake.Select(r => r.Name).ToArray());
            CollectionAssert.AreEqual(new[] { Category.Begin, Category.Begin, Category.End }, firstTake.Select(r => r.Category).ToArray());
            Assert.AreEqual("Outer", secondTake.Single().Name);
            Assert.AreEqual(Category.End, secondTake.Single().Category);
        }
    }
}
