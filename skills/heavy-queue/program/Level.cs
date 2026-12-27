// How much the user lets the queue load the PC, and what the PC has: processor threads and graphics memory.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

/// state\level.txt: "jobs=2" and "cores=12". The user sets it in the Load panel; everything that waits or runs reads it every second.
/// Without the file it is one job at a time on all threads. With "auto=1" everybody works the level out from what the user does
/// (Presence.cs); the two numbers are then only what it was when Auto was chosen.
public class Level
{
    public const int MostJobs = 4, FewestCores = 2;
    public static readonly int Few = Math.Max(FewestCores, global::Cores.Count / 5);
    public int Jobs = 1, Cores = global::Cores.Count;
    public bool Auto;
    public string Why = "";   // of Auto

    static string At(string state) { return Path.Combine(state, "level.txt"); }

    public static Level Read(string state)
    {
        string text = "";
        try { using (var r = new StreamReader(new FileStream(At(state), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) text = r.ReadToEnd(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (Number(text, "auto", 0) == 1) return Presence.Now(state);
        var level = new Level();
        return Of(Number(text, "jobs", level.Jobs), Number(text, "cores", level.Cores));
    }

    static int Number(string text, string name, int other)
    {
        Match m = Regex.Match(text, "^" + name + @"=(\d{1,4})\b", RegexOptions.Multiline);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : other;
    }

    public static Level Of(int jobs, int cores)
    {
        return new Level { Jobs = Math.Max(0, Math.Min(MostJobs, jobs)), Cores = Math.Max(Math.Min(FewestCores, global::Cores.Count), Math.Min(global::Cores.Count, cores)) };
    }

    // Written beside and swapped in, so that nobody reads half of it.
    public void Write(string state)
    {
        Directory.CreateDirectory(state);
        string next = At(state) + ".new";
        File.WriteAllText(next, "jobs=" + Jobs + "\r\ncores=" + Cores + "\r\n" + (Auto ? "auto=1\r\n" : ""));
        for (int i = 0; ; i++)
            try { if (File.Exists(At(state))) File.Replace(next, At(state), null); else File.Move(next, At(state)); return; }
            catch (IOException) { if (i == 20) throw; System.Threading.Thread.Sleep(25); }   // somebody reads it this moment
    }

    public override string ToString()
    {
        return (Auto ? "auto, " + Why + ": " : "") + (Jobs == 0 ? "paused, nothing new starts" : Jobs == 1 ? "1 job at a time" : "up to " + Jobs + " jobs at once") + ", " + Cores + " of " + global::Cores.Count + " threads";
    }
}

/// The processor's threads in the order jobs get them: the slow (efficiency) cores first, then the fast ones from the last down.
/// Windows and games prefer the first fast ones, so those stay free the longest. Only the first 64 threads of a PC are used.
public static class Cores
{
    /// Threads of slow cores, 0 when all cores are of one kind.
    public static int Slow { get; private set; }
    static readonly List<ulong> order = Order();
    public static int Count { get { return order.Count; } }
    public static ulong All { get { return Mask(Count); } }
    public static ulong Mask(int threads) { return order.Take(threads).Aggregate(0UL, (all, one) => all | one); }

    static List<ulong> Order()
    {
        var cores = new List<KeyValuePair<byte, ulong>>();   // speed class, its threads
        int size = 0;
        GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref size);   // 0: one record for each core
        IntPtr b = Marshal.AllocHGlobal(size);
        try
        {
            if (GetLogicalProcessorInformationEx(0, b, ref size))
                for (int at = 0; at < size; at += Marshal.ReadInt32(b, at + 4))
                    if (Marshal.ReadInt16(b, at + 40) == 0) cores.Add(new KeyValuePair<byte, ulong>(Marshal.ReadByte(b, at + 9), (ulong)Marshal.ReadInt64(b, at + 32)));
        }
        finally { Marshal.FreeHGlobal(b); }
        if (cores.Count == 0) return Enumerable.Range(0, Math.Min(64, Environment.ProcessorCount)).Select(i => 1UL << i).ToList();
        if (cores.Any(c => c.Key != cores[0].Key)) Slow = cores.Where(c => c.Key == cores.Min(x => x.Key)).Sum(c => Enumerable.Range(0, 64).Count(i => (c.Value >> i & 1) != 0));
        return cores.OrderBy(c => c.Key).ThenByDescending(c => c.Value).SelectMany(c => Enumerable.Range(0, 64).Select(i => 1UL << i).Where(bit => (c.Value & bit) != 0)).ToList();
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetLogicalProcessorInformationEx(int kind, IntPtr buffer, ref int size);
}

/// The first NVIDIA card, asked through its driver. Null when there is none; cards of other makers are not measured.
public static class Gpu
{
    [StructLayout(LayoutKind.Sequential)] struct Memory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] struct Use { public uint Gpu, Memory; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr card);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr card, out Memory memory);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr card, out Use use);

    static IntPtr card;
    static bool none;

    static bool Found()
    {
        if (card != IntPtr.Zero || none) return !none;
        try { none = nvmlInit_v2() != 0 || nvmlDeviceGetHandleByIndex_v2(0, out card) != 0; }
        catch (DllNotFoundException) { none = true; }
        catch (EntryPointNotFoundException) { none = true; }
        return !none;
    }

    public static bool There { get { return Found(); } }
    public static double? FreeGB() { Memory m; return Found() && nvmlDeviceGetMemoryInfo(card, out m) == 0 ? m.Free / 1073741824.0 : (double?)null; }
    public static int? Percent() { Use u; return Found() && nvmlDeviceGetUtilizationRates(card, out u) == 0 ? (int)u.Gpu : (int?)null; }
}
