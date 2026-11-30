namespace InstantTraceViewer.Adb
{
    public static class AndroidUid
    {
        // Linux UIDs are UserHandle.PER_USER_RANGE apart for each Android user (profile).
        private const uint PerUserRange = 100000;
        private const uint FirstApplicationUid = 10000;
        private const uint FirstIsolatedUid = 99000;

        // Well-known Android UIDs (AIDs) from android_filesystem_config.h. These are shared across
        // many system packages (sharedUserId), so listing every package under them is noise -- we
        // display the canonical AID name instead. Applies only to UIDs below FIRST_APPLICATION_UID
        // (10000); user-installed apps always use their package name.
        public static readonly IReadOnlyDictionary<uint, string> KnownSystemNames = new Dictionary<uint, string>
        {
            [0] = "root",
            [1000] = "system",
            [1001] = "radio",
            [1002] = "bluetooth",
            [1003] = "graphics",
            [1004] = "input",
            [1005] = "audio",
            [1006] = "camera",
            [1007] = "log",
            [1009] = "mount",
            [1010] = "wifi",
            [1011] = "adb",
            [1013] = "media",
            [1014] = "dhcp",
            [1019] = "drm",
            [1020] = "mdnsr",
            [1021] = "gps",
            [1023] = "media_rw",
            [1024] = "mtp",
            [1027] = "nfc",
            [1036] = "logd",
            [1041] = "audioserver",
            [1046] = "mediacodec",
            [1047] = "cameraserver",
            [1053] = "webview_zygote",
            [1058] = "tombstoned",
            [1066] = "statsd",
            [1067] = "incidentd",
            [1069] = "lmkd",
            [1073] = "network_stack",
            [2000] = "shell",
            [9999] = "nobody",
        };

        /// <summary>
        /// The UID without its Android user, which is what packages.list and the AIDs above use.
        /// </summary>
        public static uint GetAppId(uint uid) => uid % PerUserRange;

        /// <summary>
        /// Formats a UID like the USER column of Android's ps, e.g. "system", "u0_a57" (app), "u0_i3" (isolated process)
        /// or "u10_system" (a system UID in another user).
        /// </summary>
        public static string FormatUserName(uint uid)
        {
            uint userId = uid / PerUserRange;
            uint appId = GetAppId(uid);
            if (appId >= FirstIsolatedUid)
            {
                return $"u{userId}_i{appId - FirstIsolatedUid}";
            }

            if (appId >= FirstApplicationUid)
            {
                return $"u{userId}_a{appId - FirstApplicationUid}";
            }

            string systemName = KnownSystemNames.TryGetValue(appId, out string name) ? name : appId.ToString();
            return userId == 0 ? systemName : $"u{userId}_{systemName}";
        }
    }
}
