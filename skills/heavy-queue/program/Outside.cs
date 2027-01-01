// What loads the PC besides the jobs of the queue: a game, or programs that keep the processor or the graphics card busy. A measurement
// does not start beside it (Heavy.cs), and the Load panel shows it. Like for the games, no handle to any program is opened.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

public static class Outside
{
    /// Seconds without such a load until the PC counts as calm. The checks take less.
    public static readonly double Calm = double.Parse(Environment.GetEnvironmentVariable("HEAVY_CALM") ?? "30", CultureInfo.InvariantCulture);
    static readonly double Every = Math.Min(5, Calm / 6);

    // Percent that count as a load: one program alone, or all together; for the processor at least two and four whole threads. A browser, a
    // chat and the sessions themselves easily come to 15 together. A service of Windows counts half and not in the sum: the virus scanner and
    // the file system work along with the jobs.
    static readonly double OnePercent = Math.Max(15, 200.0 / Environment.ProcessorCount), AllPercent = Math.Max(30, 400.0 / Environment.ProcessorCount);
    const double CardPercent = 25;

    /// Percent of the processor and the graphics card that programs outside the queue use, below 0 when not known.
    public static double Cpu = -1, Card = -1;

    static string load;     // what loads it now
    static DateTime looked, calm;
    static int busyLooks;

    /// The user's lock in the Load panel: no measurement starts, for when they use the PC in a way that is not noticed here. A file of its
    /// own, so that it stays whatever happens to the level.
    public static bool Locked
    {
        get { return File.Exists(LockFile); }
        set { if (value) { Directory.CreateDirectory(Heavy.State); File.WriteAllText(LockFile, ""); } else File.Delete(LockFile); }
    }

    static string LockFile { get { return Path.Combine(Heavy.State, "measure-lock.txt"); } }

    /// What stands in the way of a measurement this moment, null when nothing does. On fewer threads its numbers would say nothing.
    public static string Now(Level level)
    {
        return Locked ? "locked in the Load panel" : level.Cores < Cores.Count ? "the level gives only " + level.Cores + " of " + Cores.Count + " threads" : load;
    }

    /// The same, also until the PC has been calm for a while.
    public static string Hinders(Level level)
    {
        return Now(level) ?? ((DateTime.UtcNow - calm).TotalSeconds < Calm ? Settling : null);
    }

    public const string Settling = "the PC has to stay calm for half a minute first";

    /// Call it about once a second, never from two threads at once.
    public static void Look(string state)
    {
        DateTime now = DateTime.UtcNow;
        double gone = (now - looked).TotalSeconds;
        if (gone >= 0 && gone < Every) return;
        looked = now;
        if (gone < 0 || gone > 5 * Every + 2) { calm = now; busyLooks = 0; before = null; }   // the first look, or the PC slept
        string pretended = Presence.Pretend(state);
        string busy = pretended == null ? Busy() : pretended.StartsWith("busy ") ? pretended.Substring(5) + " loads the processor" : null;
        if (pretended != null) { Cpu = busy == null ? 4 : 40; Card = 0; }
        busyLooks = busy == null ? 0 : busyLooks + 1;
        load = Presence.Game(state) ?? (busyLooks > 1 ? busy : null);   // one busy look alone is a program that starts
        if (load != null) calm = now;
    }

    // ------------------------------------------------------------------ programs

    class Program { public int Pid, Session; public long Time; public string Name; }

    static Dictionary<Tuple<int, long>, Program> before;   // by process number and start, numbers are given out again
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static long read;

    static string Busy()
    {
        if (IntPtr.Size != 8) return null;   // the places in Windows' answers below are those of a 64-bit process
        // Asked before and after, so that a process of a job that ends or starts meanwhile is not taken for somebody else's.
        HashSet<int> ours = Jobs();
        var now = Programs();
        long at = clock.ElapsedTicks;
        ours.UnionWith(Jobs());
        string card = OnTheCard(ours, now.Values.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Name));
        string cpu = null;
        if (before == null) Cpu = -1;
        else
        {
            double whole = (at - read) / (double)Stopwatch.Frequency * 1e7 * Environment.ProcessorCount / 100;   // one percent
            var used = now.Where(p => p.Value.Pid != 0 && !ours.Contains(p.Value.Pid)).Select(p =>
            {
                Program old;
                return new { p.Value.Name, p.Value.Session, Percent = (p.Value.Time - (before.TryGetValue(p.Key, out old) ? old.Time : 0)) / whole };
            }).ToList();
            Cpu = used.Where(p => p.Session != 0).Sum(p => p.Percent);   // services are in session 0
            var most = used.GroupBy(p => p.Name).Select(g => new { g.Key, Percent = g.Sum(p => p.Session == 0 ? p.Percent / 2 : p.Percent) }).OrderByDescending(g => g.Percent).First();
            if (most.Percent >= OnePercent || Cpu >= AllPercent) cpu = most.Key + " loads the processor";
        }
        before = now; read = at;
        return cpu ?? card;
    }

    static HashSet<int> Jobs() { return new HashSet<int>(Heavy.Running().SelectMany(r => Job.PidsOf(r.Pid))); }

    static Dictionary<Tuple<int, long>, Program> Programs()
    {
        for (int size = 1 << 20; ; size *= 2)
        {
            IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                int answer = NtQuerySystemInformation(5, b, size, IntPtr.Zero);   // SystemProcessInformation
                if (answer == unchecked((int)0xC0000004) && size < 1 << 26) continue;   // too small
                var all = new Dictionary<Tuple<int, long>, Program>();
                for (int at = 0, next = 1; answer == 0 && next != 0; at += next)
                {
                    next = Marshal.ReadInt32(b, at);
                    IntPtr name = Marshal.ReadIntPtr(b, at + 64);
                    var p = new Program
                    {
                        Pid = (int)Marshal.ReadInt64(b, at + 80), Session = Marshal.ReadInt32(b, at + 100), Time = Marshal.ReadInt64(b, at + 40) + Marshal.ReadInt64(b, at + 48),
                        Name = name == IntPtr.Zero ? "" : Path.GetFileNameWithoutExtension(Marshal.PtrToStringUni(name, Marshal.ReadInt16(b, at + 56) / 2))
                    };
                    all[Tuple.Create(p.Pid, Marshal.ReadInt64(b, at + 32))] = p;
                }
                return all;
            }
            finally { Marshal.FreeHGlobal(b); }
        }
    }

    // ------------------------------------------------------------------ graphics card

    static IntPtr query, counter;
    static bool none;   // Windows before 2017 does not count it

    // The busiest part of any card (drawing, copying, video), without what the jobs do on it.
    static string OnTheCard(HashSet<int> ours, Dictionary<int, string> names)
    {
        Card = -1;
        if (query == IntPtr.Zero && !none)
            none = PdhOpenQuery(null, IntPtr.Zero, out query) != 0 || PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter) != 0;
        if (none || PdhCollectQueryData(query) != 0) return null;
        int size = 0, count;
        PdhGetFormattedCounterArray(counter, 0x200, ref size, out count, IntPtr.Zero);   // as double
        if (size == 0) return null;   // the first look: it needs two
        IntPtr b = Marshal.AllocHGlobal(size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, 0x200, ref size, out count, b) != 0) return null;
            var parts = new Dictionary<string, Dictionary<int, double>>();
            for (int at = 0; at < count * 24; at += 24)
            {
                double percent = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(b, at + 16));
                if (Marshal.ReadInt32(b, at + 8) > 1 || percent <= 0) continue;   // not a valid number
                Match m = Regex.Match(Marshal.PtrToStringUni(Marshal.ReadIntPtr(b, at)), @"^pid_(\d+)_(.+)$");
                int pid;
                if (!m.Success || !int.TryParse(m.Groups[1].Value, out pid) || ours.Contains(pid)) continue;
                Dictionary<int, double> part;
                if (!parts.TryGetValue(m.Groups[2].Value, out part)) parts[m.Groups[2].Value] = part = new Dictionary<int, double>();
                part[pid] = percent;
            }
            Card = parts.Count == 0 ? 0 : Math.Min(100, parts.Values.Max(p => p.Values.Sum()));
            if (Card < CardPercent) return null;
            int most = parts.Values.OrderByDescending(p => p.Values.Sum()).First().OrderByDescending(p => p.Value).First().Key;
            return (names.ContainsKey(most) ? names[most] : "a program") + " loads the graphics card";
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int size, IntPtr got);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhGetFormattedCounterArray(IntPtr counter, int format, ref int size, out int count, IntPtr items);
}
