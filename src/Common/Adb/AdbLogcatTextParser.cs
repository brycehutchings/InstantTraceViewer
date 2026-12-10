using System.Globalization;
using System.Text;

namespace InstantTraceViewer.Adb
{
    /// <summary>
    /// Parses text logcat dumps in the `threadtime` format (the default output of `adb logcat -d`)
    /// along with its `-v` modifiers (`year`, `usec`, `zone`, `uid`) and `--------- beginning of <buffer>` headers.
    /// </summary>
    public static class AdbLogcatTextParser
    {
        private const string BeginningOfPrefix = "--------- beginning of ";
        private const string SwitchToPrefix = "--------- switch to ";
        private const int SniffBufferSize = 8 * 1024;
        private const int SniffMaxLines = 20;

        public static bool IsBufferHeader(ReadOnlySpan<char> line)
            => line.StartsWith(BeginningOfPrefix, StringComparison.Ordinal) ||
               line.StartsWith(SwitchToPrefix, StringComparison.Ordinal);

        public static bool TryParseLine(
            ReadOnlySpan<char> line,
            int defaultYear,
            out AdbLogEntry entry,
            out bool hasUid)
        {
            entry = null!;
            hasUid = false;

            int pos = 0;
            SkipSpaces(line, ref pos);

            // Date: YYYY-MM-DD or MM-DD
            if (!TryReadToken(line, ref pos, out ReadOnlySpan<char> dateToken) ||
                !TryParseDate(dateToken, defaultYear, out int year, out int month, out int day))
            {
                return false;
            }

            // Time: HH:MM:SS.fff[fff]
            if (!TryReadToken(line, ref pos, out ReadOnlySpan<char> timeToken) ||
                !TryParseTime(timeToken, out int hour, out int minute, out int second, out long subsecondTicks))
            {
                return false;
            }

            DateTime timestamp = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified)
                .AddTicks(subsecondTicks);

            // Optional timezone modifier (-v zone): +HHMM, -HHMM, +HH:MM, -HH:MM, Z, UTC, GMT
            int afterTimePos = pos;
            if (TryReadToken(line, ref pos, out ReadOnlySpan<char> maybeZone) && IsTimezoneToken(maybeZone))
            {
                // Consumed timezone token.
            }
            else
            {
                pos = afterTimePos;
            }

            // Read [uid] pid tid priority.
            // Disambiguation is unambiguous because priority is a single non-digit letter (V/D/I/W/E/F/A/S/?),
            // whereas pid and tid are integers.
            if (!TryReadToken(line, ref pos, out ReadOnlySpan<char> token1) ||
                !TryReadToken(line, ref pos, out ReadOnlySpan<char> token2) ||
                !TryReadToken(line, ref pos, out ReadOnlySpan<char> token3))
            {
                return false;
            }

            uint? uid = null;
            int pid;
            int tid;
            AdbLogPriority priority;

            if (TryParsePriority(token3, out priority) &&
                TryParseNonNegativeInt(token1, out pid) &&
                TryParseNonNegativeInt(token2, out tid))
            {
                // Standard threadtime: PID TID P
            }
            else if (TryReadToken(line, ref pos, out ReadOnlySpan<char> token4) &&
                TryParsePriority(token4, out priority) &&
                TryParseNonNegativeInt(token2, out pid) &&
                TryParseNonNegativeInt(token3, out tid))
            {
                // threadtime,uid: UID PID TID P
                hasUid = true;
                if (AndroidUid.TryParseUid(token1, out uint parsedUid))
                {
                    uid = parsedUid;
                }
            }
            else
            {
                return false;
            }

            SkipSpaces(line, ref pos);
            ReadOnlySpan<char> rest = line.Slice(pos);

            // liblog formats `%-8s: %s`, so ": " separates tag from message even when the tag itself contains a colon (e.g. "SSRM:w  : msg").
            string tag;
            string message;
            int sepIdx = rest.IndexOf(": ", StringComparison.Ordinal);
            if (sepIdx >= 0)
            {
                tag = rest.Slice(0, sepIdx).TrimEnd().ToString();
                message = rest.Slice(sepIdx + 2).ToString();
            }
            else if (rest.TrimEnd().EndsWith(':'))
            {
                int lastColon = rest.LastIndexOf(':');
                tag = rest.Slice(0, lastColon).TrimEnd().ToString();
                message = string.Empty;
            }
            else
            {
                return false;
            }

            entry = new AdbLogEntry
            {
                ProcessId = pid,
                ThreadId = tid,
                Uid = uid,
                TimeStamp = new DateTimeOffset(timestamp, TimeSpan.Zero),
                Priority = priority,
                Id = AdbLogId.Unknown,
                Tag = tag,
                Message = message,
            };
            return true;
        }

        public static IEnumerable<AdbLogEntry> Parse(TextReader reader, int defaultYear, CancellationToken cancellationToken = default)
        {
            AdbLogEntry? pending = null;
            StringBuilder? continuationBuilder = null;

            string? line;
            while (!cancellationToken.IsCancellationRequested && (line = reader.ReadLine()) != null)
            {
                ReadOnlySpan<char> span = line.AsSpan();

                if (IsBufferHeader(span))
                {
                    if (pending != null)
                    {
                        yield return FinalizePending(pending, ref continuationBuilder);
                        pending = null;
                    }

                    continue;
                }

                if (TryParseLine(span, defaultYear, out AdbLogEntry parsed, out _))
                {
                    if (pending != null)
                    {
                        yield return FinalizePending(pending, ref continuationBuilder);
                    }

                    pending = parsed;
                    continue;
                }

                if (pending != null)
                {
                    continuationBuilder ??= new StringBuilder(pending.Message);
                    continuationBuilder.Append('\n');
                    continuationBuilder.Append(line);
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    yield return new AdbLogEntry
                    {
                        ProcessId = -1,
                        ThreadId = -1,
                        Priority = AdbLogPriority.Unknown,
                        Id = AdbLogId.Unknown,
                        Tag = string.Empty,
                        Message = line,
                    };
                }
            }

            if (pending != null && !cancellationToken.IsCancellationRequested)
            {
                yield return FinalizePending(pending, ref continuationBuilder);
            }
        }

        public static bool IsLogcatFile(string filePath)
            => SniffFile(filePath, out _);

        public static bool SniffFile(string filePath, out bool hasUid)
        {
            hasUid = false;

            try
            {
                // Detect the BOM so UTF-16 dumps (e.g. Windows PowerShell 5.1 `adb logcat > file.txt`) are not mistaken for binary.
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                char[] buffer = new char[SniffBufferSize];
                int charsRead = streamReader.ReadBlock(buffer, 0, buffer.Length);
                if (charsRead == 0)
                {
                    return false;
                }

                // Reject binary files immediately.
                if (Array.IndexOf(buffer, '\0', 0, charsRead) >= 0)
                {
                    return false;
                }

                using var reader = new StringReader(new string(buffer, 0, charsRead));

                int nonEmptyLines = 0;
                bool sawBufferHeader = false;
                string? line;
                while (nonEmptyLines < SniffMaxLines && (line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    nonEmptyLines++;

                    if (IsBufferHeader(line.AsSpan()))
                    {
                        sawBufferHeader = true;
                        continue;
                    }

                    if (TryParseLine(line.AsSpan(), DateTime.Now.Year, out _, out hasUid))
                    {
                        return true;
                    }
                }

                return sawBufferHeader;
            }
            catch
            {
                return false;
            }
        }

        private static AdbLogEntry FinalizePending(AdbLogEntry pending, ref StringBuilder? continuationBuilder)
        {
            if (continuationBuilder == null)
            {
                return pending;
            }

            string fullMessage = continuationBuilder.ToString();
            continuationBuilder = null;
            return new AdbLogEntry
            {
                ProcessId = pending.ProcessId,
                ThreadId = pending.ThreadId,
                Uid = pending.Uid,
                TimeStamp = pending.TimeStamp,
                Priority = pending.Priority,
                Id = pending.Id,
                Tag = pending.Tag,
                Message = fullMessage,
            };
        }

        private static void SkipSpaces(ReadOnlySpan<char> line, ref int pos)
        {
            while (pos < line.Length && (line[pos] == ' ' || line[pos] == '\t'))
            {
                pos++;
            }
        }

        private static bool TryReadToken(ReadOnlySpan<char> line, ref int pos, out ReadOnlySpan<char> token)
        {
            SkipSpaces(line, ref pos);
            int start = pos;
            while (pos < line.Length && line[pos] != ' ' && line[pos] != '\t')
            {
                pos++;
            }

            token = line.Slice(start, pos - start);
            return !token.IsEmpty;
        }

        private static bool TryParseDate(ReadOnlySpan<char> token, int defaultYear, out int year, out int month, out int day)
        {
            year = defaultYear;
            month = 0;
            day = 0;

            bool explicitYear;
            if (token.Length == 10 && token[4] == '-' && token[7] == '-')
            {
                explicitYear = true;
                if (!TryParseExactDigits(token.Slice(0, 4), out year) ||
                    !TryParseExactDigits(token.Slice(5, 2), out month) ||
                    !TryParseExactDigits(token.Slice(8, 2), out day))
                {
                    return false;
                }
            }
            else if (token.Length == 5 && token[2] == '-')
            {
                explicitYear = false;
                if (!TryParseExactDigits(token.Slice(0, 2), out month) ||
                    !TryParseExactDigits(token.Slice(3, 2), out day))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1)
            {
                return false;
            }

            if (!explicitYear && month == 2 && day == 29 && !DateTime.IsLeapYear(year))
            {
                // Adjust to the nearest prior leap year so 02-29 dumps opened in a non-leap year still parse.
                year = 2024;
            }

            return day <= DateTime.DaysInMonth(year, month);
        }

        private static bool TryParseTime(ReadOnlySpan<char> token, out int hour, out int minute, out int second, out long subsecondTicks)
        {
            hour = 0;
            minute = 0;
            second = 0;
            subsecondTicks = 0;

            if (token.Length < 10 || token[2] != ':' || token[5] != ':' || token[8] != '.')
            {
                return false;
            }

            if (!TryParseExactDigits(token.Slice(0, 2), out hour) ||
                !TryParseExactDigits(token.Slice(3, 2), out minute) ||
                !TryParseExactDigits(token.Slice(6, 2), out second))
            {
                return false;
            }

            if (hour > 23 || minute > 59 || second > 59)
            {
                return false;
            }

            ReadOnlySpan<char> frac = token.Slice(9);
            if (frac.IsEmpty || frac.Length > 9)
            {
                return false;
            }

            // Convert up to 7 fractional digits to 100ns ticks; ignore digits beyond 100ns precision.
            long ticks = 0;
            long multiplier = 1_000_000;
            for (int i = 0; i < frac.Length; i++)
            {
                char c = frac[i];
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }

                if (multiplier > 0)
                {
                    ticks += (c - '0') * multiplier;
                    multiplier /= 10;
                }
            }

            subsecondTicks = ticks;
            return true;
        }

        private static bool IsTimezoneToken(ReadOnlySpan<char> token)
        {
            if (token.Equals("Z", StringComparison.Ordinal) ||
                token.Equals("UTC", StringComparison.Ordinal) ||
                token.Equals("GMT", StringComparison.Ordinal))
            {
                return true;
            }

            if (token.Length == 5 && (token[0] == '+' || token[0] == '-'))
            {
                return TryParseExactDigits(token.Slice(1, 2), out int h) && h <= 23 &&
                       TryParseExactDigits(token.Slice(3, 2), out int m) && m <= 59;
            }

            if (token.Length == 6 && (token[0] == '+' || token[0] == '-') && token[3] == ':')
            {
                return TryParseExactDigits(token.Slice(1, 2), out int h) && h <= 23 &&
                       TryParseExactDigits(token.Slice(4, 2), out int m) && m <= 59;
            }

            return false;
        }

        private static bool TryParsePriority(ReadOnlySpan<char> token, out AdbLogPriority priority)
        {
            if (token.Length != 1)
            {
                priority = AdbLogPriority.Unknown;
                return false;
            }

            switch (token[0])
            {
                case 'V': priority = AdbLogPriority.Verbose; return true;
                case 'D': priority = AdbLogPriority.Debug; return true;
                case 'I': priority = AdbLogPriority.Info; return true;
                case 'W': priority = AdbLogPriority.Warn; return true;
                case 'E': priority = AdbLogPriority.Error; return true;
                case 'F':
                case 'A': priority = AdbLogPriority.Fatal; return true;
                case 'S': priority = AdbLogPriority.Silent; return true;
                case '?': priority = AdbLogPriority.Unknown; return true;
                default: priority = AdbLogPriority.Unknown; return false;
            }
        }

        private static bool TryParseNonNegativeInt(ReadOnlySpan<char> token, out int value)
            => int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out value);

        private static bool TryParseExactDigits(ReadOnlySpan<char> span, out int value)
        {
            value = 0;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }

                value = value * 10 + (c - '0');
            }

            return !span.IsEmpty;
        }
    }
}
