using System.Globalization;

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

        private static readonly IReadOnlyDictionary<string, uint> KnownSystemUidsByName =
            KnownSystemNames.ToDictionary(kvp => kvp.Value, kvp => kvp.Key, StringComparer.Ordinal);

        /// <summary>
        /// The UID without its Android user, which is what packages.list and the AIDs above use.
        /// </summary>
        public static uint GetAppId(uint uid) => uid % PerUserRange;

        /// <summary>
        /// Parses a UID token as printed by `adb logcat -v uid` or `ps` (e.g. "1000", "system", "u0_a57", "u0_i3", "u10_system").
        /// </summary>
        public static bool TryParseUid(ReadOnlySpan<char> token, out uint uid)
        {
            uid = 0;
            if (token.IsEmpty)
            {
                return false;
            }

            if (uint.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out uid))
            {
                return true;
            }

            if (token[0] == 'u' && token.Length >= 4)
            {
                int userEnd = 1;
                while (userEnd < token.Length && char.IsAsciiDigit(token[userEnd]))
                {
                    userEnd++;
                }

                if (userEnd > 1 && userEnd < token.Length &&
                    uint.TryParse(token.Slice(1, userEnd - 1), NumberStyles.None, CultureInfo.InvariantCulture, out uint userId) &&
                    userId <= (uint.MaxValue - PerUserRange) / PerUserRange)
                {
                    int suffixStart = token[userEnd] == '_' ? userEnd + 1 : userEnd;
                    if (suffixStart < token.Length)
                    {
                        ReadOnlySpan<char> suffix = token.Slice(suffixStart);
                        if (suffix.Length >= 2 &&
                            uint.TryParse(suffix.Slice(1), NumberStyles.None, CultureInfo.InvariantCulture, out uint appId))
                        {
                            (uint offset, uint maxAppIdExclusive)? range = suffix[0] switch
                            {
                                'a' => (FirstApplicationUid, FirstIsolatedUid - FirstApplicationUid),
                                's' => (0u, FirstApplicationUid),
                                'i' => (FirstIsolatedUid, PerUserRange - FirstIsolatedUid),
                                _ => null,
                            };

                            if (range.HasValue && appId < range.Value.maxAppIdExclusive)
                            {
                                uid = userId * PerUserRange + range.Value.offset + appId;
                                return true;
                            }
                        }

                        if (KnownSystemUidsByName.TryGetValue(suffix.ToString(), out uint systemAppId))
                        {
                            uid = userId * PerUserRange + systemAppId;
                            return true;
                        }
                    }
                }
            }

            return KnownSystemUidsByName.TryGetValue(token.ToString(), out uid);
        }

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
