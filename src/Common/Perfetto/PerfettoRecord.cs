namespace InstantTraceViewer.Perfetto
{
    public enum Source {
        Metadata,

        TrackEvent,
        FTrace,
        LogcatDefault,
        LogcatRadio,
        LogcatEvents,
        LogcatSystem,
        LogcatCrash,
        LogcatStats,
        LogcatSecurity,
        LogcatKernel,
    };

    public enum Category { 
        None,Begin,
        End,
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
        public string Name;
        public Source Source;
        public Category Category;
        public Priority Priority;
        public DateTime Timestamp;
        public NamedValue[] NamedValues;
    }
}
