using System;
using System.Globalization;

namespace NeMonitor.Services
{
    public static class Formatters
    {
        public static string CompactTokens(double tokens)
        {
            double abs = Math.Abs(tokens);
            if (abs >= 1_000_000_000) return (tokens / 1_000_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + "B";
            if (abs >= 100_000_000) return (tokens / 1_000_000.0).ToString("0", CultureInfo.InvariantCulture) + "M";
            if (abs >= 10_000_000) return (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
            if (abs >= 1_000_000) return (tokens / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + "M";
            if (abs >= 100_000) return (tokens / 1_000.0).ToString("0", CultureInfo.InvariantCulture) + "K";
            if (abs >= 1_000) return (tokens / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
            return Math.Round(tokens).ToString("0", CultureInfo.InvariantCulture);
        }

        public static string DurationShort(TimeSpan? span)
        {
            if (!span.HasValue) return "unknown";
            var ts = span.Value;
            if (ts <= TimeSpan.Zero) return "now";
            if (ts.TotalDays >= 1.0)
            {
                int days = (int)Math.Floor(ts.TotalDays);
                return ts.Hours == 0 ? $"{days}d" : $"{days}d {ts.Hours}h";
            }
            if (ts.TotalHours >= 1.0)
            {
                int hours = (int)Math.Floor(ts.TotalHours);
                return ts.Minutes == 0 ? $"{hours}h" : $"{hours}h {ts.Minutes}m";
            }
            return $"{Math.Max(1, ts.Minutes)}m";
        }

        public static string HoursSpan(double hours)
        {
            if (hours < 1.0) return $"{Math.Max(1, (int)Math.Round(hours * 60.0))}m";
            if (hours < 48.0) return $"{hours:0.#}h";
            return $"{hours / 24.0:0.#}d";
        }

        public static string Percent(double value, int decimals = 1)
        {
            string fmt = decimals == 0 ? "0" : "0." + new string('0', decimals);
            return value.ToString(fmt, CultureInfo.InvariantCulture) + "%";
        }

        public static string LocalTimestampCompact(DateTimeOffset utc)
        {
            var local = utc.ToLocalTime();
            return local.ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture);
        }

        public static string LocalDayTime(DateTimeOffset utc)
        {
            var local = utc.ToLocalTime();
            return local.ToString("ddd h:mm tt", CultureInfo.InvariantCulture);
        }

        public static string ShortDayClock(DateTimeOffset utc)
        {
            var local = utc.ToLocalTime();
            return local.Minute == 0
                ? local.ToString("ddd h tt", CultureInfo.InvariantCulture)
                : local.ToString("ddd h:mm tt", CultureInfo.InvariantCulture);
        }

        public static string Hour12(int localHour)
        {
            int h = ((localHour % 24) + 24) % 24;
            int h12 = h % 12;
            if (h12 == 0) h12 = 12;
            string suffix = h < 12 ? "AM" : "PM";
            return $"{h12} {suffix}";
        }

        public static string HourRange(int startHour, int endHourInclusive)
        {
            int endExcl = (endHourInclusive + 1) % 24;
            return $"{Hour12(startHour)} to {Hour12(endExcl)}";
        }

        public static string ShortGroupName(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "Models";
            string lower = label.Trim().ToLowerInvariant();
            if (lower.Contains("gemini")) return "Gemini";
            if (lower.Contains("claude") || lower.Contains("gpt") || lower.Contains("third")) return "Claude & GPT";
            return label.Length > 16 ? label.Substring(0, 14) + ".." : label;
        }

        public static string ShortModelName(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return "Unknown";
            string m = model.Trim().ToLowerInvariant();
            if (m.Contains("neon")) return m.Contains("xhigh") ? "Gemini Neon XHigh" : m.Contains("high") ? "Gemini Neon High" : m.Contains("low") ? "Gemini Neon Low" : "Gemini Neon";
            if (m.Contains("carbon")) return m.Contains("high") ? "Gemini Carbon High" : m.Contains("low") ? "Gemini Carbon Low" : "Gemini Carbon";
            if (m.Contains("hydrogen")) return m.Contains("high") ? "Gemini Hydrogen High" : m.Contains("low") ? "Gemini Hydrogen Low" : "Gemini Hydrogen";
            if (m.Contains("claude")) return "Claude";
            if (m.Contains("gpt")) return "GPT";
            return model.Length > 24 ? model.Substring(0, 22) + ".." : model;
        }
    }
}
