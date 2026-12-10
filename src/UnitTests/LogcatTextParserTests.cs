using InstantTraceViewer.Adb;

namespace InstantTraceViewerTests
{
    [TestClass]
    public class LogcatTextParserTests
    {
        [TestMethod]
        public void DefaultThreadtimeAndBufferHeaders()
        {
            string input = string.Join('\n', [
                "--------- beginning of system",
                "12-31 16:00:12.282   840   840 D SPL     : pipe read-fd [9] write-fd [10]",
                "12-31 16:00:12.640   848   848 E vold    : Error getting bootctrl v1.0 module.",
                "--------- beginning of main",
                "12-10 09:01:26.633  1932  8526 I SSRM:w  : limitFanStrength:: setting step = 2",
                "--------- beginning of crash",
                "12-10 09:01:27.001  5000  5001 F DEBUG   : Abort message: 'fatal'",
            ]);

            var entries = AdbLogcatTextParser.Parse(new StringReader(input), defaultYear: 2026).ToList();
            Assert.AreEqual(4, entries.Count);

            Assert.AreEqual(AdbLogId.Unknown, entries[0].Id);
            Assert.AreEqual(840, entries[0].ProcessId);
            Assert.AreEqual(840, entries[0].ThreadId);
            Assert.IsNull(entries[0].Uid);
            Assert.AreEqual(AdbLogPriority.Debug, entries[0].Priority);
            Assert.AreEqual("SPL", entries[0].Tag);
            Assert.AreEqual("pipe read-fd [9] write-fd [10]", entries[0].Message);
            Assert.AreEqual(new DateTime(2026, 12, 31, 16, 0, 12, 282), entries[0].TimeStamp.DateTime);

            Assert.AreEqual(AdbLogId.Unknown, entries[1].Id);
            Assert.AreEqual(AdbLogPriority.Error, entries[1].Priority);
            Assert.AreEqual("vold", entries[1].Tag);

            // Tag containing a colon should not split on the first colon.
            Assert.AreEqual(AdbLogId.Unknown, entries[2].Id);
            Assert.AreEqual(1932, entries[2].ProcessId);
            Assert.AreEqual(8526, entries[2].ThreadId);
            Assert.AreEqual(AdbLogPriority.Info, entries[2].Priority);
            Assert.AreEqual("SSRM:w", entries[2].Tag);
            Assert.AreEqual("limitFanStrength:: setting step = 2", entries[2].Message);

            Assert.AreEqual(AdbLogId.Unknown, entries[3].Id);
            Assert.AreEqual(AdbLogPriority.Fatal, entries[3].Priority);
            Assert.AreEqual("DEBUG", entries[3].Tag);
            Assert.AreEqual("Abort message: 'fatal'", entries[3].Message);
        }

        [TestMethod]
        public void ThreadtimeModifiersYearUsecZoneUid()
        {
            string input = string.Join('\n', [
                "2025-02-28 08:15:30.123456 -0800  1000   840   841 W MyTag   : numeric uid",
                "2025-02-28 08:15:30.123456 +05:30 root   100   101 I init    : system name uid",
                "2025-02-28 08:15:30.123456 UTC  u0_a123 2000  2001 V AppTag  : app uid",
                "2025-02-28 08:15:30.123456 Z    u10_i3  3000  3001 D IsoTag  : isolated uid",
                "2025-02-28 08:15:30.123456      vendor_x 4000 4001 E VenTag  : unknown symbolic uid",
            ]);

            var entries = AdbLogcatTextParser.Parse(new StringReader(input), defaultYear: 2026).ToList();
            Assert.AreEqual(5, entries.Count);

            Assert.AreEqual(new DateTime(2025, 2, 28, 8, 15, 30).AddTicks(1_234_560), entries[0].TimeStamp.DateTime);
            Assert.AreEqual(1000u, entries[0].Uid);
            Assert.AreEqual(840, entries[0].ProcessId);
            Assert.AreEqual(841, entries[0].ThreadId);
            Assert.AreEqual("MyTag", entries[0].Tag);
            Assert.AreEqual("numeric uid", entries[0].Message);

            Assert.AreEqual(0u, entries[1].Uid);
            Assert.AreEqual("init", entries[1].Tag);

            Assert.AreEqual(10123u, entries[2].Uid);
            Assert.AreEqual(AdbLogPriority.Verbose, entries[2].Priority);

            Assert.AreEqual(1099003u, entries[3].Uid);
            Assert.AreEqual("IsoTag", entries[3].Tag);

            Assert.IsNull(entries[4].Uid);
            Assert.AreEqual(4000, entries[4].ProcessId);
            Assert.AreEqual(4001, entries[4].ThreadId);
            Assert.AreEqual("VenTag", entries[4].Tag);
        }

        [TestMethod]
        public void EmptyTagEmptyMessageAndLeapDay()
        {
            string input = string.Join('\n', [
                "02-29 12:00:00.001   10   11 I : empty tag",
                "02-29 12:00:00.002   10   11 D TagOnly :",
                "02-29 12:00:00.003   10   11 D TagOnly : ",
            ]);

            // Non-leap defaultYear should still parse 02-29 without failing.
            var entries = AdbLogcatTextParser.Parse(new StringReader(input), defaultYear: 2025).ToList();
            Assert.AreEqual(3, entries.Count);

            Assert.AreEqual("", entries[0].Tag);
            Assert.AreEqual("empty tag", entries[0].Message);
            Assert.AreEqual(2, entries[0].TimeStamp.Month);
            Assert.AreEqual(29, entries[0].TimeStamp.Day);

            Assert.AreEqual("TagOnly", entries[1].Tag);
            Assert.AreEqual("", entries[1].Message);

            Assert.AreEqual("TagOnly", entries[2].Tag);
            Assert.AreEqual("", entries[2].Message);
        }

        [TestMethod]
        public void ContinuationLinesAndPreambleRows()
        {
            string input = string.Join('\n', [
                "Device: Pixel",
                "",
                "12-10 09:00:00.000   500   501 E AndroidRuntime: FATAL EXCEPTION: main",
                "java.lang.NullPointerException",
                "\tat com.example.App.run(App.java:42)",
                "--------- beginning of system",
                "12-10 09:00:01.000   600   601 I SysTag  : after crash",
            ]);

            var entries = AdbLogcatTextParser.Parse(new StringReader(input), defaultYear: 2026).ToList();
            Assert.AreEqual(3, entries.Count);

            // Preamble before first logcat line becomes a raw row.
            Assert.AreEqual(-1, entries[0].ProcessId);
            Assert.AreEqual(-1, entries[0].ThreadId);
            Assert.AreEqual(AdbLogPriority.Unknown, entries[0].Priority);
            Assert.AreEqual("Device: Pixel", entries[0].Message);

            // Continuation lines are appended to the previous record's message.
            Assert.AreEqual("AndroidRuntime", entries[1].Tag);
            Assert.AreEqual(
                "FATAL EXCEPTION: main\njava.lang.NullPointerException\n\tat com.example.App.run(App.java:42)",
                entries[1].Message);

            // Next record after buffer header parses cleanly without being appended to the prior message.
            Assert.AreEqual("SysTag", entries[2].Tag);
            Assert.AreEqual("after crash", entries[2].Message);
        }

        [TestMethod]
        public void SniffFileDistinguishesLogcatFromOtherFiles()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"itv_logcat_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string standardDump = Path.Combine(tempDir, "standard.txt");
                File.WriteAllText(standardDump, "--------- beginning of main\n12-31 16:00:12.282   840   840 D SPL     : hello\n");
                Assert.IsTrue(AdbLogcatTextParser.SniffFile(standardDump, out bool hasUid));
                Assert.IsFalse(hasUid);

                string uidDump = Path.Combine(tempDir, "uid.log");
                File.WriteAllText(uidDump, "12-31 16:00:12.282  1000   840   840 I Tag     : with uid\n");
                Assert.IsTrue(AdbLogcatTextParser.SniffFile(uidDump, out hasUid));
                Assert.IsTrue(hasUid);

                // Windows PowerShell 5.1 redirection writes UTF-16LE with a BOM.
                string utf16Dump = Path.Combine(tempDir, "utf16.txt");
                File.WriteAllText(utf16Dump, "--------- beginning of main\r\n12-31 16:00:12.282   840   840 D SPL     : hello\r\n", System.Text.Encoding.Unicode);
                Assert.IsTrue(AdbLogcatTextParser.IsLogcatFile(utf16Dump));

                string plainText = Path.Combine(tempDir, "notes.txt");
                File.WriteAllText(plainText, "Hello world\nThis is just a normal text file.\n");
                Assert.IsFalse(AdbLogcatTextParser.IsLogcatFile(plainText));

                string binaryFile = Path.Combine(tempDir, "bin.dat");
                File.WriteAllBytes(binaryFile, [0x00, 0x01, 0x02, 0x03]);
                Assert.IsFalse(AdbLogcatTextParser.IsLogcatFile(binaryFile));
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [TestMethod]
        public void ProcessTrackerParsesAllStartProcFormats()
        {
            var tracker = new AdbLogcatProcessTracker();

            string[] startProcMessages =
            [
                // Android 8+ with process suffix and {package/component}
                "Start proc 1001:com.example.app:remote/u0a123 for activity {com.example.app/com.example.app.MainActivity}",
                // Pre-Android 8 without :procName/uidToken
                "Start proc 1002 for service {com.legacy.app/com.legacy.app.Svc}",
                // "for added application" without braces
                "Start proc 3162:com.sec.android.secxrcontrollerservice/1000 for added application com.sec.android.secxrcontrollerservice",
                // "for added application" with process suffix and app UID
                "Start proc 4496:com.qualcomm.qti.services.systemhelper:systemhelper_service/u0a204 for added application com.qualcomm.qti.services.systemhelper:systemhelper_service",
                // Bracketed class with trailing "for "
                "Start proc 3047:WebViewLoader-arm64-v8a/1037 [android.webkit.WebViewLibraryLoader$RelroFileCreator] for ",
                // Truncated "for"
                "Start proc 14815:com.microsoft.rdc.androidx.dev/u0a255 for",
            ];

            for (int i = 0; i < startProcMessages.Length; i++)
            {
                tracker.Observe(new AdbLogEntry { Tag = "ActivityManager", Message = startProcMessages[i] }, rowIndex: i);
            }

            Assert.AreEqual("com.example.app:remote", tracker.GetProcessName(1001, 0));
            Assert.AreEqual("com.example.app", tracker.GetPackageName(10123, 0));

            Assert.AreEqual("com.legacy.app", tracker.GetProcessName(1002, 1));

            Assert.AreEqual("com.sec.android.secxrcontrollerservice", tracker.GetProcessName(3162, 2));
            Assert.AreEqual("com.sec.android.secxrcontrollerservice", tracker.GetPackageName(1000, 2));

            Assert.AreEqual("com.qualcomm.qti.services.systemhelper:systemhelper_service", tracker.GetProcessName(4496, 3));
            Assert.AreEqual("com.qualcomm.qti.services.systemhelper", tracker.GetPackageName(10204, 3));

            Assert.AreEqual("WebViewLoader-arm64-v8a", tracker.GetProcessName(3047, 4));
            Assert.AreEqual("WebViewLoader-arm64-v8a", tracker.GetPackageName(1037, 4));

            Assert.AreEqual("com.microsoft.rdc.androidx.dev", tracker.GetProcessName(14815, 5));
            Assert.AreEqual("com.microsoft.rdc.androidx.dev", tracker.GetPackageName(10255, 5));
        }

        [TestMethod]
        public void ProcessTrackerParsesOtherSystemMessages()
        {
            var tracker = new AdbLogcatProcessTracker(allowRetroactive: true);

            tracker.Observe(new AdbLogEntry { ProcessId = 1932, Tag = "SystemServer", Message = "SYSTEM_SERVER_START" }, rowIndex: 10);
            tracker.Observe(new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Process com.samsung.android.honeyboard (pid 4044) has died: prcp IMPB" }, rowIndex: 20);
            tracker.Observe(new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Killing 10698:com.google.android.webview:sandboxed_process0/u0a164 (adj 0): isolated not needed" }, rowIndex: 30);
            tracker.Observe(new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Force stopping com.microsoft.rdc.androidx appid=10254 user=0: deletePackageX" }, rowIndex: 40);
            tracker.Observe(new AdbLogEntry { ProcessId = 13509, Tag = "DEBUG", Message = "pid: 12550, tid: 13505, name: MainNetIO(udp)  >>> com.microsoft.rdc.androidx.dev <<<" }, rowIndex: 50);

            Assert.AreEqual("system_server", tracker.GetProcessName(1932, 0));
            Assert.AreEqual("com.samsung.android.honeyboard", tracker.GetProcessName(4044, 0));
            Assert.AreEqual("com.google.android.webview:sandboxed_process0", tracker.GetProcessName(10698, 0));
            Assert.AreEqual("com.google.android.webview", tracker.GetPackageName(10164, 0));
            Assert.AreEqual("com.microsoft.rdc.androidx", tracker.GetPackageName(10254, 0));
            Assert.AreEqual("com.microsoft.rdc.androidx.dev", tracker.GetProcessName(12550, 0));
        }

        [TestMethod]
        public void ProcessTrackerRetroactiveNamingAndPidReuse()
        {
            var tracker = new AdbLogcatProcessTracker(allowRetroactive: true);

            // Pre-existing process dies at row 100 -> retroactively names rows 0..100.
            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Process com.first.app (pid 5000) has died: cch" },
                rowIndex: 100);

            // PID 5000 is reused via Start proc at row 200.
            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Start proc 5000:com.second.app/u0a50 for activity {com.second.app/.Main}" },
                rowIndex: 200);

            // Second process dies at row 300.
            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Process com.second.app (pid 5000) has died: cch" },
                rowIndex: 300);

            // Third process reuses PID 5000 without an observed Start proc, discovered via death at row 400 -> retroactively covers 301..400.
            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Process com.third.app (pid 5000) has died: cch" },
                rowIndex: 400);

            Assert.AreEqual("com.first.app", tracker.GetProcessName(5000, 0));
            Assert.AreEqual("com.first.app", tracker.GetProcessName(5000, 100));
            // Trailing logs between death (100) and next Start proc (200) stay attributed to com.first.app.
            Assert.AreEqual("com.first.app", tracker.GetProcessName(5000, 150));
            Assert.AreEqual("com.second.app", tracker.GetProcessName(5000, 200));
            Assert.AreEqual("com.second.app", tracker.GetProcessName(5000, 300));
            // Without Start proc, com.third.app splits at com.second.app's DeathRow (300) and stays open past 400.
            Assert.AreEqual("com.third.app", tracker.GetProcessName(5000, 301));
            Assert.AreEqual("com.third.app", tracker.GetProcessName(5000, 400));
            Assert.AreEqual("com.third.app", tracker.GetProcessName(5000, 450));
        }

        [TestMethod]
        public void ProcessTrackerNonRetroactiveModePreservesEarlierRows()
        {
            var tracker = new AdbLogcatProcessTracker(allowRetroactive: false);

            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Process com.late.app (pid 6000) has died: cch" },
                rowIndex: 50);

            Assert.IsNull(tracker.GetProcessName(6000, 49));
            Assert.AreEqual("com.late.app", tracker.GetProcessName(6000, 50));
            // Trailing logs after death stay attributed to com.late.app until another process claims the PID.
            Assert.AreEqual("com.late.app", tracker.GetProcessName(6000, 51));

            // UID package names added at later rows must not mutate earlier rows in non-retroactive mode.
            tracker.AddPackageName(10300, "com.shared.a", rowIndex: 10);
            tracker.AddPackageName(10300, "com.shared.b", rowIndex: 30);

            Assert.IsNull(tracker.GetPackageName(10300, 9));
            Assert.AreEqual("com.shared.a", tracker.GetPackageName(10300, 10));
            Assert.AreEqual("com.shared.a", tracker.GetPackageName(10300, 29));
            Assert.AreEqual("com.shared.a,com.shared.b", tracker.GetPackageName(10300, 30));
        }

        [TestMethod]
        public void SwitchToDividersAreSkippedAndUidParsingIsStrict()
        {
            string input = string.Join('\n', [
                "12-10 09:00:00.000   500   501 I TagA    : first",
                "--------- switch to main",
                "12-10 09:00:01.000   500   501 I TagB    : second",
            ]);

            var entries = AdbLogcatTextParser.Parse(new StringReader(input), defaultYear: 2026).ToList();
            Assert.AreEqual(2, entries.Count);
            Assert.AreEqual("first", entries[0].Message);
            Assert.AreEqual("second", entries[1].Message);

            Assert.IsFalse(AndroidUid.TryParseUid("+1000", out _));
            Assert.IsFalse(AndroidUid.TryParseUid(" 1000", out _));
            Assert.IsFalse(AndroidUid.TryParseUid("u0_a999999", out _));
            Assert.IsFalse(AndroidUid.TryParseUid("u0_i1000", out _));
            Assert.IsFalse(AndroidUid.TryParseUid("u0_s10000", out _));
            Assert.IsTrue(AndroidUid.TryParseUid("u0_a123", out uint appUid));
            Assert.AreEqual(10123u, appUid);
        }

        [TestMethod]
        public void ClientSideActivityManagerTagDoesNotRenameAppToSystemServer()
        {
            var tracker = new AdbLogcatProcessTracker(allowRetroactive: true);

            tracker.Observe(
                new AdbLogEntry { ProcessId = 1932, Tag = "ActivityManager", Message = "Start proc 7777:com.example.client/u0a77 for activity {com.example.client/.Main}" },
                rowIndex: 10);
            tracker.Observe(
                new AdbLogEntry { ProcessId = 7777, Tag = "ActivityManager", Message = "Could not query launch counts" },
                rowIndex: 20);

            Assert.AreEqual("system_server", tracker.GetProcessName(1932, 0));
            Assert.AreEqual("com.example.client", tracker.GetProcessName(7777, 10));
            Assert.AreEqual("com.example.client", tracker.GetProcessName(7777, 25));
        }
    }
}
