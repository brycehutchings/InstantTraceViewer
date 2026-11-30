namespace InstantTraceViewer.Perfetto
{
    public enum Source
    {
        Metadata,

        TrackEvent,
        FTrace,

        // Process lifetime, signals, memory kills and suspend/resume, mostly from kernel (ftrace) events.
        System,
        LogcatDefault,
        LogcatRadio,
        LogcatEvents,
        LogcatSystem,
        LogcatCrash,
        LogcatStats,
        LogcatSecurity,
        LogcatKernel,
    };

    public enum EventType
    {
        None,
        Begin,
        End,
        Counter,
    }

    public enum Priority
    {
        Verbose,
        Debug,
        Info,
        Warning,
        Error,
        Fatal,
    }

    public struct PerfettoRecord
    {
        public int Pid;
        public string ProcessName;
        public int Tid;
        public string ThreadName;

        // The Android (Linux) user ID of the process, and its display name (system UID name, package names or user name).
        public int? Uid;
        public string UidName;
        public string Name;
        public Source Source;
        public EventType Type;

        // Comma-separated TrackEvent (or counter track) categories.
        public string Category;
        public Priority Priority;
        public DateTime Timestamp;
        public NamedValue[] NamedValues;
    }
}
