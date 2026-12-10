using System;
using InstantTraceViewer.Adb;

namespace InstantTraceViewerUI.Logcat
{
    public struct LogcatRecord
    {
        public int ProcessId;

        public int ThreadId;

        public uint? Uid;

        public AdbLogPriority Priority;

        public AdbLogId LogId;

        public string Tag;

        public string Message;

        public DateTime Timestamp;
    }
}
