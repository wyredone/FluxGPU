using System;
using System.Collections.Generic;
using System.Globalization;

namespace GpuMonitor
{
    // ------------------------------------------------------------------------------------------------
    // "Who's using the P40" (P2-1): nvidia-smi --query-compute-apps parsing and ordering (pure, tested)
    // ------------------------------------------------------------------------------------------------

    sealed class GpuProcess
    {
        public int Pid;
        public string Path;           // full path as nvidia-smi reports it; null when nvidia-smi cannot see it
        public string WindowsName;    // name from Windows (no path) when nvidia-smi could not give one
        public double? UsedMiB;       // null = [N/A]: the driver does not report it (normal in WDDM mode)
    }

    enum ProcessListState { Off, Connecting, Idle, Active, Error }

    sealed class ProcessReport
    {
        public ProcessListState State;
        public List<GpuProcess> Top = new List<GpuProcess>();
        public int Total;
        public bool AnyMemoryUnknown;
        public string Message;        // Connecting / Error text, already user-facing

        public static ProcessReport Status(ProcessListState state, string message)
        {
            return new ProcessReport { State = state, Message = message };
        }
    }

    static class ComputeApps
    {
        public const string Query = "--id=0 --query-compute-apps=pid,process_name,used_memory --format=csv,noheader,nounits";
        public const string FallbackQuery = "--id=0 --query-compute-apps=pid,used_memory --format=csv,noheader,nounits";

        public static bool RejectsProcessName(string text)
        {
            return text != null && text.IndexOf("process_name", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (text.IndexOf("not recognized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 text.IndexOf("not a valid field", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public const int TopCount = 3, MaxNameChars = 30;

        // Rows are "pid, process_name, used_memory". The name is a full path and may itself contain commas,
        // so the PID is the first field, the memory the last, and the name everything in between.
        // Returns null (and the error text) when the output is an error message rather than rows.
        public static List<GpuProcess> Parse(string text, out string error, bool includesName = true)
        {
            error = null;
            List<GpuProcess> list = new List<GpuProcess>();
            Dictionary<int, GpuProcess> byPid = new Dictionary<int, GpuProcess>();
            if (text == null) return list;
            foreach (string raw in text.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("No running", StringComparison.OrdinalIgnoreCase)) continue;   // some drivers print this instead of nothing
                string[] f = line.Split(',');
                int pid;
                if ((includesName ? f.Length < 3 : f.Length != 2) || !int.TryParse(f[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0)
                {
                    error = line.Length > 300 ? line.Substring(0, 300) + "\u2026" : line;
                    return null;
                }
                string name = includesName ? string.Join(",", f, 1, f.Length - 2).Trim() : null;
                double? mem = Memory(f[f.Length - 1]);
                GpuProcess seen;
                if (byPid.TryGetValue(pid, out seen))
                {
                    // One process can hold several contexts: add up what is known.
                    if (mem.HasValue) seen.UsedMiB = (seen.UsedMiB ?? 0) + mem.Value;
                    continue;
                }
                GpuProcess p = new GpuProcess { Pid = pid, Path = NameUnavailable(name) ? null : name, UsedMiB = mem };
                byPid[pid] = p;
                list.Add(p);
            }
            return list;
        }

        // "[Insufficient Permissions]", "[N/A]", "[Not Found]" or blank: nvidia-smi could not read the name.
        public static bool NameUnavailable(string name)
        {
            return string.IsNullOrEmpty(name) || name.StartsWith("[", StringComparison.Ordinal);
        }

        public static double? Memory(string s)
        {
            if (s == null) return null;
            s = s.Trim();
            if (s.EndsWith("MiB", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 3).Trim();
            return NvidiaSmiCsv.Num(s, 0, 1048576);
        }

        // Biggest first; [N/A] after every known value; ties by PID so the order never flickers.
        public static int Compare(GpuProcess a, GpuProcess b)
        {
            if (a.UsedMiB.HasValue != b.UsedMiB.HasValue) return a.UsedMiB.HasValue ? -1 : 1;
            if (a.UsedMiB.HasValue)
            {
                int c = b.UsedMiB.Value.CompareTo(a.UsedMiB.Value);
                if (c != 0) return c;
            }
            return a.Pid.CompareTo(b.Pid);
        }

        public static ProcessReport BuildReport(List<GpuProcess> all)
        {
            ProcessReport r = new ProcessReport { Total = all.Count };
            if (all.Count == 0) { r.State = ProcessListState.Idle; r.Message = "No compute processes (idle)"; return r; }
            List<GpuProcess> sorted = new List<GpuProcess>(all);
            sorted.Sort(Compare);
            r.State = ProcessListState.Active;
            r.Top = sorted.GetRange(0, Math.Min(TopCount, sorted.Count));
            foreach (GpuProcess p in r.Top) if (!p.UsedMiB.HasValue) r.AnyMemoryUnknown = true;
            return r;
        }

        public static string FileNameOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string p = path.Trim().Trim('"');
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            string name = cut >= 0 ? p.Substring(cut + 1) : p;
            return name.Length > 0 ? name : p;
        }

        public static string Ellipsize(string s, int max)
        {
            if (s == null || s.Length <= max || max < 2) return s;
            return s.Substring(0, max - 1) + "\u2026";
        }

        public static string DisplayName(GpuProcess p)
        {
            if (p.Path != null) return Ellipsize(FileNameOf(p.Path), MaxNameChars);
            if (!string.IsNullOrEmpty(p.WindowsName)) return Ellipsize(p.WindowsName, MaxNameChars);
            return "PID " + p.Pid.ToString(CultureInfo.InvariantCulture) + " (access denied)";
        }

        public static string Tooltip(GpuProcess p)
        {
            string where = p.Path ?? (string.IsNullOrEmpty(p.WindowsName)
                ? "nvidia-smi and Windows could not read this process's name (it may belong to another user or a service; FluxGPU does not run as admin)"
                : p.WindowsName + " (nvidia-smi could not read the full path; the name comes from Windows)");
            return where + "\nPID " + p.Pid.ToString(CultureInfo.InvariantCulture) + "   \u00B7   GPU memory " + MemoryText(p.UsedMiB);
        }

        public static string MemoryText(double? mib)
        {
            if (!mib.HasValue) return "n/a";
            if (mib.Value >= 1024) return (mib.Value / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            return mib.Value.ToString("0", CultureInfo.InvariantCulture) + " MiB";
        }

        public static string LogSummary(ProcessReport r)
        {
            List<string> parts = new List<string>();
            foreach (GpuProcess p in r.Top) parts.Add(DisplayName(p) + " " + MemoryText(p.UsedMiB));
            return r.Total + " process" + (r.Total == 1 ? "" : "es") + (parts.Count > 0 ? ": " + string.Join(", ", parts.ToArray()) : "");
        }
    }
}
