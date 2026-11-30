using Google.Protobuf;
using InstantTraceViewer;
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

        private static TracePacket ServiceEventPacket(ulong bootTimestamp, TracingServiceEvent serviceEvent)
            => new TracePacket { Timestamp = bootTimestamp, TrustedPacketSequenceId = 1, ServiceEvent = serviceEvent };

        // Like the tracing service does for each flush and read requested by a consumer.
        private static void FlushAndRead(PerfettoPacketProcessor processor, ulong flushStarted, ulong flushCompleted)
        {
            processor.ProcessPacket(ServiceEventPacket(flushStarted, new TracingServiceEvent { FlushStarted = true }));
            processor.ProcessPacket(ServiceEventPacket(flushCompleted, new TracingServiceEvent { AllDataSourcesFlushed = true }));
            processor.ProcessPacket(ServiceEventPacket(flushCompleted, new TracingServiceEvent { ReadTracingBuffersCompleted = true }));
        }

        private const ulong Second = 1_000_000_000;

        [TestMethod]
        public void ReadyRecordsAreOlderThanFlushStartMinusSlack()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(SliceBeginPacket(10 * Second, sequenceId: 2, "A", trackUuid: 1));
            processor.ProcessPacket(FtracePrintPacket((9 * Second, 11, "I|10|B")));
            processor.ProcessPacket(SliceBeginPacket(10_600_000_000, sequenceId: 2, "C", trackUuid: 1));
            FlushAndRead(processor, flushStarted: 11 * Second, flushCompleted: 11 * Second + 3_000_000);
            CollectionAssert.AreEqual(new[] { "B", "A" }, processor.TakeReadyRecords().Select(r => r.Name).ToArray(), "C is within the slack of the flush start.");
            Assert.IsEmpty(processor.TakeReadyRecords(), "Nothing more is ready until the next read.");

            // D was committed late, but is still released in order with C. A record stamped near boot can't stall release.
            processor.ProcessPacket(SliceBeginPacket(10_550_000_000, sequenceId: 3, "D", trackUuid: 2));
            processor.ProcessPacket(SliceBeginPacket(12 * Second, sequenceId: 2, "E", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(1, sequenceId: 4, "Zero", trackUuid: 3));
            FlushAndRead(processor, flushStarted: 12_500_000_000, flushCompleted: 12_500_000_000 + 3_000_000);
            CollectionAssert.AreEqual(new[] { "Zero", "D", "C" }, processor.TakeReadyRecords().Select(r => r.Name).ToArray());
            Assert.AreEqual(1, processor.LateRecordCount, "Only the record stamped near boot is older than records already taken.");

            Assert.AreEqual("E", processor.TakeRecords().Single().Name);
        }

        [TestMethod]
        public void ReleaseCutoffUsesFlushStartEvenIfFlushTimedOut()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(SliceBeginPacket(9_400_000_000, sequenceId: 2, "A", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(9_600_000_000, sequenceId: 2, "B", trackUuid: 1));

            // A timed out flush is still reported as completed, but a producer may not have committed its data.
            FlushAndRead(processor, flushStarted: 10 * Second, flushCompleted: 15 * Second);
            CollectionAssert.AreEqual(new[] { "A" }, processor.TakeReadyRecords().Select(r => r.Name).ToArray());

            // Older tracing services don't emit FlushStarted, so the flush's completion time is used instead.
            processor.ProcessPacket(ServiceEventPacket(20 * Second, new TracingServiceEvent { AllDataSourcesFlushed = true }));
            processor.ProcessPacket(ServiceEventPacket(20 * Second, new TracingServiceEvent { ReadTracingBuffersCompleted = true }));
            CollectionAssert.AreEqual(new[] { "B" }, processor.TakeReadyRecords().Select(r => r.Name).ToArray());
        }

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
            Assert.AreEqual(EventType.Begin, records[0].Type);
            Assert.AreEqual("Work", records[1].Name, "SliceEnd name should be inferred from the matching SliceBegin.");
            Assert.AreEqual(EventType.End, records[1].Type);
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
        public void TimestampsUseLatestPrecedingClockSnapshot()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1000, realtimeOffset: RealtimeOffset));
            processor.ProcessPacket(ClockSnapshotPacket(1_000_000, realtimeOffset: RealtimeOffset + 500));
            processor.ProcessPacket(SliceBeginPacket(500, sequenceId: 1, "BeforeFirst", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(990_000, sequenceId: 1, "Middle", trackUuid: 1));
            processor.ProcessPacket(SliceBeginPacket(1_100_000, sequenceId: 1, "AfterSecond", trackUuid: 1));

            var records = processor.TakeRecords();

            // Like trace_processor, the latest snapshot at or before the timestamp is used, or else the first snapshot.
            Assert.AreEqual(BootToDateTime(500, RealtimeOffset), records.Single(r => r.Name == "BeforeFirst").Timestamp);
            Assert.AreEqual(BootToDateTime(990_000, RealtimeOffset), records.Single(r => r.Name == "Middle").Timestamp);
            Assert.AreEqual(BootToDateTime(1_100_000, RealtimeOffset + 500), records.Single(r => r.Name == "AfterSecond").Timestamp);
        }

        [TestMethod]
        public void TimestampsConvertThroughIntermediateClocks()
        {
            var processor = new PerfettoPacketProcessor();

            // No snapshot has both MONOTONIC and REALTIME, so conversion must go through BOOTTIME.
            processor.ProcessPacket(new TracePacket
            {
                ClockSnapshot = new ClockSnapshot
                {
                    Clocks =
                    {
                        new ClockSnapshot.Types.Clock { ClockId = (uint)BuiltinClock.Monotonic, Timestamp = 100 },
                        new ClockSnapshot.Types.Clock { ClockId = (uint)BuiltinClock.Boottime, Timestamp = 1100 },
                    },
                },
            });
            processor.ProcessPacket(ClockSnapshotPacket(1100));
            var packet = SliceBeginPacket(200, sequenceId: 1, "A", trackUuid: 1);
            packet.TimestampClockId = (uint)BuiltinClock.Monotonic;
            processor.ProcessPacket(packet);

            Assert.AreEqual(BootToDateTime(1200), processor.TakeRecords().Single().Timestamp);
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
            CollectionAssert.AreEqual(new[] { EventType.Begin, EventType.Begin, EventType.End }, firstTake.Select(r => r.Type).ToArray());
            Assert.AreEqual("Outer", secondTake.Single().Name);
            Assert.AreEqual(EventType.End, secondTake.Single().Type);
        }

        private static TracePacket TrackDescriptorPacket(TrackDescriptor descriptor, uint sequenceId = 1) => new TracePacket { TrustedPacketSequenceId = sequenceId, TrackDescriptor = descriptor };

        [TestMethod]
        public void CounterTracksProvideNameUnitsAndIncrementalValues()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(TrackDescriptorPacket(new TrackDescriptor { Uuid = 1, Process = new ProcessDescriptor { Pid = 10, ProcessName = "myproc" } }));
            processor.ProcessPacket(TrackDescriptorPacket(new TrackDescriptor
            {
                Uuid = 2,
                ParentUuid = 1,
                Name = "MemoryKb",
                Counter = new CounterDescriptor { IsIncremental = true, UnitMultiplier = 1024, Unit = CounterDescriptor.Types.Unit.SizeBytes, Categories = { "memory" } },
            }));
            foreach (long delta in new long[] { 5, 3 })
            {
                processor.ProcessPacket(new TracePacket { Timestamp = 100, TrustedPacketSequenceId = 1, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Counter, TrackUuid = 2, CounterValue = delta } });
            }

            var records = processor.TakeRecords();

            Assert.HasCount(2, records);
            Assert.IsTrue(records.All(r => r.Name == "MemoryKb" && r.Type == EventType.Counter && r.Category == "memory" && r.Pid == 10 && r.ProcessName == "myproc"));
            CollectionAssert.AreEqual(new object[] { 5.0 * 1024, 8.0 * 1024 }, records.Select(r => r.NamedValues[0].Value).ToArray());
            Assert.AreEqual("bytes", records[0].NamedValues[1].Value);
        }

        [TestMethod]
        public void SlicesNestPerTrackAndUseDefaultTrack()
        {
            const uint sequenceId = 3;
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(TrackDescriptorPacket(new TrackDescriptor { Uuid = 1, Thread = new ThreadDescriptor { Pid = 10, Tid = 11, ThreadName = "main" } }, sequenceId));
            processor.ProcessPacket(TrackDescriptorPacket(new TrackDescriptor { Uuid = 2, Name = "AsyncTrack" }, sequenceId));
            processor.ProcessPacket(new TracePacket { TrustedPacketSequenceId = sequenceId, TracePacketDefaults = new TracePacketDefaults { TrackEventDefaults = new TrackEventDefaults { TrackUuid = 1 } } });

            // Slices on two tracks written by the same sequence overlap without nesting.
            processor.ProcessPacket(new TracePacket { Timestamp = 10, TrustedPacketSequenceId = sequenceId, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.SliceBegin, Name = "OnThread", Categories = { "cat1", "cat2" } } });
            processor.ProcessPacket(SliceBeginPacket(20, sequenceId, "OnAsync", trackUuid: 2));
            processor.ProcessPacket(new TracePacket { Timestamp = 30, TrustedPacketSequenceId = sequenceId, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.SliceEnd } });
            processor.ProcessPacket(SliceEndPacket(40, sequenceId, trackUuid: 2));
            processor.ProcessPacket(SliceEndPacket(50, sequenceId, trackUuid: 2)); // Unmatched end is ignored.

            var records = processor.TakeRecords();

            CollectionAssert.AreEqual(new[] { "OnThread", "OnAsync", "OnThread", "OnAsync" }, records.Select(r => r.Name).ToArray());
            Assert.AreEqual("cat1,cat2", records[0].Category);
            Assert.AreEqual("main", records[0].ThreadName, "The default track from TracePacketDefaults is used.");
            Assert.AreEqual("AsyncTrack", records[1].NamedValues.Single(v => v.Name == "track").Value);
        }

        [TestMethod]
        public void DebugAnnotationsFormatNestedAndInternedValues()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket
            {
                TrustedPacketSequenceId = 1,
                SequenceFlags = 1,
                InternedData = new InternedData { DebugAnnotationStringValues = { new InternedString { Iid = 7, Str = Google.Protobuf.ByteString.CopyFromUtf8("interned") } } },
            });
            var trackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "E", TrackUuid = 1 };
            trackEvent.DebugAnnotations.Add(new DebugAnnotation { Name = "s", StringValueIid = 7 });
            trackEvent.DebugAnnotations.Add(new DebugAnnotation { Name = "arr", ArrayValues = { new DebugAnnotation { IntValue = 1 }, new DebugAnnotation { BoolValue = true } } });
            trackEvent.DebugAnnotations.Add(new DebugAnnotation { Name = "dict", DictEntries = { new DebugAnnotation { Name = "k", DoubleValue = 1.5 } } });
            trackEvent.DebugAnnotations.Add(new DebugAnnotation { Name = "p", PointerValue = 0xAB });
            trackEvent.DebugAnnotations.Add(new DebugAnnotation { Name = "proto", ProtoTypeName = ".perfetto.protos.SourceLocation", ProtoValue = new SourceLocation { FileName = "a.cc" }.ToByteString() });
            processor.ProcessPacket(new TracePacket { Timestamp = 10, TrustedPacketSequenceId = 1, TrackEvent = trackEvent });

            var values = processor.TakeRecords().Single().NamedValues.ToDictionary(v => v.Name, v => (string)v.Value);

            Assert.AreEqual("interned", values["s"]);
            Assert.AreEqual("[1, true]", values["arr"]);
            Assert.AreEqual("{k=1.5}", values["dict"]);
            Assert.AreEqual("0xAB", values["p"]);
            Assert.AreEqual("{ \"fileName\": \"a.cc\" }", values["proto"]);
        }

        [TestMethod]
        public void PacketsNeedingLostIncrementalStateAreSkipped()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            // Incremental state is invalid until first cleared, since the start of the sequence may have been lost.
            processor.ProcessPacket(new TracePacket { Timestamp = 5, TrustedPacketSequenceId = 1, SequenceFlags = 2, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "Uncleared", TrackUuid = 1 } });
            processor.ProcessPacket(new TracePacket { TrustedPacketSequenceId = 1, SequenceFlags = 1, InternedData = new InternedData { EventNames = { new EventName { Iid = 1, Name = "Before" } } } });
            processor.ProcessPacket(new TracePacket { Timestamp = 10, TrustedPacketSequenceId = 1, SequenceFlags = 2, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, NameIid = 1, TrackUuid = 1 } });
            processor.ProcessPacket(new TracePacket { Timestamp = 20, TrustedPacketSequenceId = 1, SequenceFlags = 2, PreviousPacketDropped = true, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, NameIid = 1, TrackUuid = 1 } });
            processor.ProcessPacket(new TracePacket { TrustedPacketSequenceId = 1, SequenceFlags = 1, InternedData = new InternedData { EventNames = { new EventName { Iid = 1, Name = "After" } } } });
            processor.ProcessPacket(new TracePacket { Timestamp = 30, TrustedPacketSequenceId = 1, SequenceFlags = 2, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, NameIid = 1, TrackUuid = 1 } });

            CollectionAssert.AreEqual(new[] { "Before", "After" }, processor.TakeRecords().Select(r => r.Name).ToArray());
            Assert.AreEqual(2, processor.SkippedPacketCount);
        }

        [TestMethod]
        public void EventsOnTracksWithMissingParentAreDropped()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket { TrackDescriptor = new TrackDescriptor { Uuid = 1, ParentUuid = 99, Counter = new CounterDescriptor() } });
            processor.ProcessPacket(new TracePacket { TrackDescriptor = new TrackDescriptor { Uuid = 2, Name = "Root" } });
            processor.ProcessPacket(new TracePacket { Timestamp = 10, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Counter, CounterValue = 1, TrackUuid = 1 } });
            processor.ProcessPacket(new TracePacket { Timestamp = 20, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "Valid", TrackUuid = 2 } });
            // Unknown tracks are treated as root tracks, not as invalid.
            processor.ProcessPacket(new TracePacket { Timestamp = 30, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "Unknown", TrackUuid = 3 } });

            CollectionAssert.AreEqual(new[] { "Valid", "Unknown" }, processor.TakeRecords().Select(r => r.Name).ToArray());
            Assert.AreEqual(1, processor.InvalidTrackEventCount);
        }

        [TestMethod]
        public void ReusedPidUsesNameCurrentAtRecordTime()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket { Timestamp = 100, ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 10, Cmdline = { "first" } } } } });
            processor.ProcessPacket(FtracePrintPacket((150, 10, "I|10|A")));
            processor.ProcessPacket(new TracePacket { Timestamp = 200, ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 10, Cmdline = { "second" } } } } });
            processor.ProcessPacket(FtracePrintPacket((250, 10, "I|10|B")));

            var records = processor.TakeRecords();

            Assert.AreEqual("first", records.Single(r => r.Name == "A").ProcessName);
            Assert.AreEqual("second", records.Single(r => r.Name == "B").ProcessName);
        }

        [TestMethod]
        public void SystraceAsyncTrackAndCounterFormats()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(FtracePrintPacket(
                (10, 11, "G|10|Track|Work|5"),
                (20, 12, "H|10|Track|5"),
                (30, 11, "N|10|Track|Mark"),
                (40, 11, "C|10|Queue|42|Blob"),
                (50, 11, "S|10|Async|7"),
                (60, 11, "F|10|Async|7"),
                (70, 11, "not a systrace event")));

            var records = processor.TakeRecords();

            CollectionAssert.AreEqual(new[] { "Work", "Work", "Mark", "Queue", "Async", "Async" }, records.Select(r => r.Name).ToArray());
            CollectionAssert.AreEqual(new[] { EventType.Begin, EventType.End, EventType.None, EventType.Counter, EventType.Begin, EventType.End }, records.Select(r => r.Type).ToArray());
            Assert.IsTrue(records.All(r => r.Pid == 10));
            Assert.AreEqual(42L, records[3].NamedValues.Single(v => v.Name == "value").Value);
        }

        [TestMethod]
        public void UidsComeFromProcessTreeAndLogcat()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket { PackagesList = new PackagesList { Packages = { new PackagesList.Types.PackageInfo { Name = "com.example", Uid = 10057 } } } });
            processor.ProcessPacket(new TracePacket
            {
                Timestamp = 100,
                ProcessTree = new ProcessTree
                {
                    Processes =
                    {
                        new ProcessTree.Types.Process { Pid = 10, Cmdline = { "app" }, Uid = 10057 },
                        new ProcessTree.Types.Process { Pid = 11, Cmdline = { "other" }, Uid = 1010058 }, // User 10's app 58.
                        new ProcessTree.Types.Process { Pid = 12, Cmdline = { "sys" }, Uid = 1000 },
                    },
                },
            });
            processor.ProcessPacket(FtracePrintPacket((150, 10, "I|10|A"), (151, 11, "I|11|B"), (152, 12, "I|12|C"), (153, 13, "I|13|Unknown")));
            var logEvent = new AndroidLogPacket.Types.LogEvent { Pid = 99, Uid = 1010057, Tag = "Log", Message = "m", Timestamp = RealtimeOffset + 200 };
            processor.ProcessPacket(new TracePacket { AndroidLog = new AndroidLogPacket { Events = { logEvent } } });

            var records = processor.TakeRecords().ToDictionary(r => r.Name);

            Assert.AreEqual((10057, "com.example"), (records["A"].Uid, records["A"].UidName));
            Assert.AreEqual((1010058, "u10_a58"), (records["B"].Uid, records["B"].UidName));
            Assert.AreEqual((1000, "system"), (records["C"].Uid, records["C"].UidName));
            Assert.IsNull(records["Unknown"].Uid);
            Assert.AreEqual((1010057, "com.example"), (records["Log"].Uid, records["Log"].UidName), "Logcat messages have their own UID.");
        }

        [TestMethod]
        public void TrackEventUidComesFromProducerOfSameProcess()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket { TrackDescriptor = new TrackDescriptor { Uuid = 1, Process = new ProcessDescriptor { Pid = 10 } } });
            processor.ProcessPacket(new TracePacket { TrackDescriptor = new TrackDescriptor { Uuid = 2, Process = new ProcessDescriptor { Pid = 20 } } });
            processor.ProcessPacket(new TracePacket { Timestamp = 10, TrustedPid = 10, TrustedUid = 10057, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "Own", TrackUuid = 1 } });
            // A producer can emit events attributed to another process, whose UID may differ.
            processor.ProcessPacket(new TracePacket { Timestamp = 20, TrustedPid = 10, TrustedUid = 10057, TrackEvent = new TrackEvent { Type = TrackEvent.Types.Type.Instant, Name = "Other", TrackUuid = 2 } });

            var records = processor.TakeRecords().ToDictionary(r => r.Name);

            Assert.AreEqual((10057, "u0_a57"), (records["Own"].Uid, records["Own"].UidName));
            Assert.IsNull(records["Other"].Uid);
        }

        [TestMethod]
        public void ProcessLifetimeAndNamesFromKernelEvents()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(new TracePacket
            {
                Timestamp = 50000,
                ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 10, Cmdline = { "zygote64" } }, new ProcessTree.Types.Process { Pid = 20, Cmdline = { "old" } } } },
            });
            processor.ProcessPacket(KernelEventsPacket(
                new FtraceEvent { Timestamp = 100000, Pid = 10, TaskNewtask = new TaskNewtaskFtraceEvent { Pid = 20, Comm = "zygote64", CloneFlags = 0 } },
                new FtraceEvent { Timestamp = 110000, Pid = 20, TaskRename = new TaskRenameFtraceEvent { Pid = 20, Newcomm = "com.app" } },
                new FtraceEvent { Timestamp = 115000, Pid = 20, TaskNewtask = new TaskNewtaskFtraceEvent { Pid = 21, Comm = "worker", CloneFlags = 0x10000 } },
                new FtraceEvent { Timestamp = 120000, Pid = 21, Print = new PrintFtraceEvent { Buf = "I|20|A" } },
                new FtraceEvent { Timestamp = 130000, Pid = 21, SchedProcessExit = new SchedProcessExitFtraceEvent { Pid = 21, Tgid = 20 } },
                new FtraceEvent { Timestamp = 140000, Pid = 20, SchedProcessExit = new SchedProcessExitFtraceEvent { Pid = 20, Tgid = 20 } }));

            var records = processor.TakeRecords();

            CollectionAssert.AreEqual(new[] { "Process", "A", "Process" }, records.Select(r => r.Name).ToArray(), "Only processes, not threads, are shown starting and exiting.");
            PerfettoRecord start = records[0], instant = records[1], exit = records[2];
            Assert.AreEqual((Source.System, EventType.Begin, 20, 20, "zygote64"), (start.Source, start.Type, start.Pid, start.Tid, start.ProcessName), "The name of the reused pid's earlier process isn't used.");
            Assert.AreEqual("ParentPid:10 ParentTid:10", NamedValue.GetCollectionString(start.NamedValues, allowMultiline: false));
            Assert.AreEqual(("com.app", "worker"), (instant.ProcessName, instant.ThreadName), "Renaming the main thread renames the process.");
            Assert.AreEqual((Source.System, EventType.End, 20), (exit.Source, exit.Type, exit.Pid));
        }

        [TestMethod]
        public void ProcessNameFromProcessTreeIsPreferredOverMainThreadName()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(KernelEventsPacket(
                new FtraceEvent { Timestamp = 100000, Pid = 10, TaskNewtask = new TaskNewtaskFtraceEvent { Pid = 20, Comm = "zygote64" } },
                new FtraceEvent { Timestamp = 110000, Pid = 20, TaskRename = new TaskRenameFtraceEvent { Pid = 20, Newcomm = "com.example.ap" } },
                new FtraceEvent { Timestamp = 120000, Pid = 20, Print = new PrintFtraceEvent { Buf = "I|20|A" } }));
            // Scanned after the process started, so it still describes the process.
            processor.ProcessPacket(new TracePacket { Timestamp = 200000, ProcessTree = new ProcessTree { Processes = { new ProcessTree.Types.Process { Pid = 20, Cmdline = { "com.example.app" } } } } });

            Assert.AreEqual("com.example.app", processor.TakeRecords().Single(r => r.Name == "A").ProcessName);
        }

        [TestMethod]
        public void SignalsKillsAndSuspendResumeFromKernelEvents()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            processor.ProcessPacket(KernelEventsPacket(
                new FtraceEvent { Timestamp = 100000, Pid = 30, SignalGenerate = new SignalGenerateFtraceEvent { Pid = 20, Sig = 9, Result = 0 } },
                new FtraceEvent { Timestamp = 110000, Pid = 20, SignalDeliver = new SignalDeliverFtraceEvent { Sig = 9 } },
                new FtraceEvent { Timestamp = 120000, Pid = 40, MarkVictim = new MarkVictimFtraceEvent { Pid = 21 } },
                new FtraceEvent { Timestamp = 130000, Pid = 50, Print = new PrintFtraceEvent { Buf = "C|50|kill_one_process|22" } },
                new FtraceEvent { Timestamp = 140000, Pid = 60, SuspendResume = new SuspendResumeFtraceEvent { Action = "suspend_enter", Val = 3, Start = 1 } },
                new FtraceEvent { Timestamp = 150000, Pid = 60, SuspendResume = new SuspendResumeFtraceEvent { Action = "suspend_enter", Val = 3, Start = 0 } }));

            var records = processor.TakeRecords();

            CollectionAssert.AreEqual(
                new[] { "Signal generated", "Signal delivered", "OOM kill", "kill_one_process", "Low memory kill", "suspend_enter(3)", "suspend_enter(3)" },
                records.Select(r => r.Name).ToArray());
            Assert.AreEqual((20, "Signal:SIGKILL (9) SenderTid:30 Result:delivered Group:False Code:0"), (records[0].Tid, NamedValue.GetCollectionString(records[0].NamedValues, allowMultiline: false)));
            Assert.AreEqual((21, 22), (records[2].Pid, records[4].Pid), "Kills are shown for the killed process.");
            Assert.AreEqual(EventType.Counter, records[3].Type, "Like trace_processor, lmkd's counter is still shown.");
            CollectionAssert.AreEqual(new[] { EventType.Begin, EventType.End }, records.Skip(5).Select(r => r.Type).ToArray());
        }

        private static TracePacket KernelEventsPacket(params FtraceEvent[] events)
        {
            var bundle = new FtraceEventBundle();
            bundle.Event.Add(events);
            return new TracePacket { FtraceEvents = bundle };
        }

        [TestMethod]
        public void AndroidLogArgsAndUnspecifiedPriority()
        {
            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(ClockSnapshotPacket(1));
            var logEvent = new AndroidLogPacket.Types.LogEvent { LogId = AndroidLogId.LidEvents, Prio = AndroidLogPriority.PrioUnspecified, Tag = "am_proc_start", Timestamp = RealtimeOffset + 5 };
            logEvent.Args.Add(new AndroidLogPacket.Types.LogEvent.Types.Arg { Name = "pid", IntValue = 10 });
            logEvent.Args.Add(new AndroidLogPacket.Types.LogEvent.Types.Arg { Name = "name", StringValue = "app" });
            processor.ProcessPacket(new TracePacket { AndroidLog = new AndroidLogPacket { Events = { logEvent } } });

            var record = processor.TakeRecords().Single();

            Assert.AreEqual(Priority.Info, record.Priority, "Like trace_processor, a missing priority is shown as info.");
            Assert.AreEqual("pid:10 name:app", NamedValue.GetCollectionString(record.NamedValues, allowMultiline: false));
        }

        [TestMethod]
        public void CompressedPacketsAreDecompressed()
        {
            var inner = new Trace { Packet = { ClockSnapshotPacket(1), SliceBeginPacket(10, 1, "Compressed", trackUuid: 1) } };
            using var compressed = new MemoryStream();
            using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                inner.WriteTo(zlib);
            }

            var processor = new PerfettoPacketProcessor();
            processor.ProcessPacket(new TracePacket { CompressedPackets = Google.Protobuf.ByteString.CopyFrom(compressed.ToArray()) });

            Assert.AreEqual("Compressed", processor.TakeRecords().Single().Name);
        }
    }
}
