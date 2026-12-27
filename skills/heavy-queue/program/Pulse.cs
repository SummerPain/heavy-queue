// Does a job still do something? Its holder looks every few seconds and marks a job that seems to hang. A mark is a hint, never a reason to
// stop a job: one that waits for another job's lock is just as silent as one that hangs.
//   silent: all its processes together use almost no processor and move almost no data, for 5 minutes, or for 1 with a message window open
//   log:    it is busy, but the log it named has not grown for 10 minutes
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

public class Pulse
{
    const double SilentCores = 0.05, SilentKB = 100;   // a second. Programs that only wait still look around now and then
    static readonly double Limit = double.Parse(Environment.GetEnvironmentVariable("HEAVY_SILENT") ?? "300", CultureInfo.InvariantCulture);   // seconds; the checks take less
    static readonly double Every = Math.Min(5, Limit / 10);

    readonly IntPtr job;
    readonly bool own;     // this process is in the job too
    readonly string log;
    double cpu, kb, silent, still, told;
    long length = -1;
    DateTime looked = DateTime.UtcNow;

    /// What to say about the job, "{0}" stands for how long; null when it is well.
    public string Sign;
    public DateTime Since;

    public Pulse(IntPtr job, bool own, string log)
    {
        this.job = job; this.own = own;
        this.log = string.IsNullOrEmpty(log) ? null : Path.GetFullPath(log);
        Used(out cpu, out kb);
    }

    /// Call it often, always from the same thread. True when Sign has changed.
    public bool Look()
    {
        double gone = (DateTime.UtcNow - looked).TotalSeconds;
        if (gone >= 0 && gone < Every) return false;
        looked = DateTime.UtcNow;
        double c, k;
        Used(out c, out k);
        bool works = c - cpu > SilentCores * gone || k - kb > SilentKB * gone;
        cpu = c; kb = k;
        gone = Math.Max(0, Math.Min(gone, 2 * Every));   // the PC slept: that is no silence of the job
        silent = works ? 0 : silent + gone;
        long now = Length();
        still = now != length || now < 0 ? 0 : still + gone;
        length = now;

        string before = Sign;
        if (silent >= Limit / 5)
        {
            if (Sign != null && silent - told < 6 * Every) return false;
            told = silent;
            HashSet<int> pids = new HashSet<int>(Job.Pids(job));
            string window = Away.MessageOf(pids);
            Sign = window == null && silent < Limit ? null : "silent for {0}, no processor and no disk"
                + (window != null ? "; a message window is open: " + window : Waits.For(pids));
            Since = DateTime.Now.AddSeconds(-silent);
        }
        else
        {
            Sign = still >= 2 * Limit ? "busy, but its log has not grown for {0}" : null;
            Since = DateTime.Now.AddSeconds(-still);
        }
        if (Sign != null) Sign = Regex.Replace(Sign.Replace('|', '/'), @"\s+", " ");
        return Sign != before;
    }

    long Length()
    {
        if (log == null) return -1;
        try { var f = new FileInfo(log); return f.Exists ? f.Length : -1; }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }

    // Seconds of processor and KB moved so far by all processes of the job, also those that ended. This thread's own work does not count.
    void Used(out double seconds, out double kilobytes)
    {
        Job.Used(job, out seconds, out kilobytes);
        long a, b, kernel, user;
        if (own && GetThreadTimes(GetCurrentThread(), out a, out b, out kernel, out user)) seconds -= (kernel + user) / 1e7;
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long made, out long ended, out long kernel, out long user);
}

/// Whether another job of the queue holds a lock (a mutex) that a silent job has open too: then it most likely waits for that one.
/// Windows can also be asked what a thread waits for (wait chains), but it does not see the waits of .NET, so of PowerShell scripts.
static class Waits
{
    public static string For(HashSet<int> pids)
    {
        var others = Heavy.Running().SelectMany(r => Job.PidsOf(r.Pid).Concat(new[] { r.Pid }).Select(p => new { p, r.Name })).Where(x => !pids.Contains(x.p))
            .GroupBy(x => x.p).ToDictionary(g => g.Key, g => g.First().Name);
        if (others.Count == 0) return "";
        uint kind;
        using (var mine = new Mutex())
        {
            long handle = mine.SafeWaitHandle.DangerousGetHandle().ToInt64();
            kind = Handles(GetCurrentProcess()).Where(h => h.Key == handle).Select(h => h.Value).FirstOrDefault();   // the number of the kind "mutex" differs between Windows versions
        }
        foreach (int pid in pids)
        {
            IntPtr process = OpenProcess(0x440, false, pid);   // QUERY_INFORMATION | DUP_HANDLE
            if (process == IntPtr.Zero) continue;
            try
            {
                foreach (var h in Handles(process).Where(h => h.Value == kind))
                {
                    IntPtr copy;
                    if (!DuplicateHandle(process, new IntPtr(h.Key), GetCurrentProcess(), out copy, 1, false, 0)) continue;   // MUTANT_QUERY_STATE
                    var owner = new Owner(); string name;
                    try { if (NtQueryMutant(copy, 1, ref owner, Marshal.SizeOf(owner), IntPtr.Zero) != 0 || !others.ContainsKey(owner.Process.ToInt32())) continue; name = NameOf(copy); }
                    finally { CloseHandle(copy); }
                    if (name != "") return "; it seems to wait for the lock \"" + name + "\", which " + others[owner.Process.ToInt32()] + " holds";
                }
            }
            finally { CloseHandle(process); }
        }
        return "";
    }

    // Every handle a process has open, and the number of its kind.
    static List<KeyValuePair<long, uint>> Handles(IntPtr process)
    {
        var all = new List<KeyValuePair<long, uint>>();
        for (int size = 1 << 17; size <= 1 << 24; size *= 4)
        {
            IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                int answer = NtQueryInformationProcess(process, 51, b, size, IntPtr.Zero);   // ProcessHandleInformation
                if (answer == unchecked((int)0xC0000004)) continue;                          // too small
                if (answer != 0) return all;
                long count = Marshal.ReadInt64(b);
                for (int i = 0; i < count; i++) all.Add(new KeyValuePair<long, uint>(Marshal.ReadInt64(b, 16 + i * 40), (uint)Marshal.ReadInt32(b, 16 + i * 40 + 28)));
                return all;
            }
            finally { Marshal.FreeHGlobal(b); }
        }
        return all;
    }

    static string NameOf(IntPtr handle)
    {
        IntPtr b = Marshal.AllocHGlobal(2048);
        try
        {
            if (NtQueryObject(handle, 1, b, 2048, IntPtr.Zero) != 0) return "";   // ObjectNameInformation: a UNICODE_STRING
            int length = Marshal.ReadInt16(b);
            string name = length == 0 ? "" : Marshal.PtrToStringUni(Marshal.ReadIntPtr(b, 8), length / 2);
            return name.Substring(name.LastIndexOf('\\') + 1);
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Owner { public IntPtr Process, Thread; }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr from, IntPtr handle, IntPtr to, out IntPtr copy, uint access, bool inherit, uint options);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr info, int size, IntPtr got);
    [DllImport("ntdll.dll")] static extern int NtQueryMutant(IntPtr handle, int kind, ref Owner info, int size, IntPtr got);
    [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr handle, int kind, IntPtr info, int size, IntPtr got);
}
