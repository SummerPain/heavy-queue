// The load of the last hour, one sample a second: state\load.bin, a ring of 3600 places of 20 bytes, so it never grows.
// Written by whoever is awake: every program that holds a turn, and the Load panel while it is open. So there is a history also when
// the panel was closed, as long as something ran; the rest stays a gap.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

public struct Sample
{
    public long Second;               // since 1970
    public float Cpu, Memory, Gpu;    // percent; the last is below 0 without a card that tells
}

public static class History
{
    public const int Seconds = 3600;
    const int Size = 20;

    static readonly DateTime start = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static long Now { get { return (long)(DateTime.UtcNow - start).TotalSeconds; } }
    public static DateTime Time(long second) { return start.AddSeconds(second).ToLocalTime(); }

    static string At(string state) { return Path.Combine(state, "load.bin"); }
    static FileStream Open(string state, FileMode mode, FileAccess access) { return new FileStream(At(state), mode, access, FileShare.ReadWrite | FileShare.Delete, Size); }

    static readonly object one = new object();
    static long idle, all, second;

    /// Call it about once a second or more often.
    public static void Note(string state)
    {
        lock (one)
        {
            long now = Now, gone = now - second;
            if (gone == 0) return;
            long i, kernel, user;
            GetSystemTimes(out i, out kernel, out user);
            float cpu = kernel + user > all ? 100f * (1 - (float)(i - idle) / (kernel + user - all)) : 0;
            idle = i; all = kernel + user; second = now;
            if (gone < 0 || gone > 5) return;   // the first call, or the PC slept: this is no load of one second
            try
            {
                using (FileStream f = Open(state, FileMode.OpenOrCreate, FileAccess.ReadWrite))
                {
                    if (f.Length < Seconds * Size) f.SetLength(Seconds * Size);
                    var b = new byte[Size];
                    f.Position = now % Seconds * Size;
                    if (f.Read(b, 0, Size) == Size && BitConverter.ToInt64(b, 0) == now) return;   // another program was here first
                    BitConverter.GetBytes(now).CopyTo(b, 0);
                    BitConverter.GetBytes(Math.Max(0, Math.Min(100, cpu))).CopyTo(b, 8);
                    BitConverter.GetBytes((float)(100 * (1 - Heavy.FreeGB() / Heavy.AllGB()))).CopyTo(b, 12);
                    BitConverter.GetBytes((float)(Gpu.Percent() ?? -1)).CopyTo(b, 16);
                    f.Position = now % Seconds * Size;
                    f.Write(b, 0, Size);
                }
            }
            catch (IOException) { }   // a picture of the load is never a reason to disturb a job
            catch (UnauthorizedAccessException) { }
        }
    }

    /// The samples of the last hour by second; a place without one has Second 0.
    public static Sample[] Read(string state, long now)
    {
        var last = new Sample[Seconds];   // [Seconds - 1] is now
        byte[] b = new byte[Seconds * Size];
        int got = 0;
        try
        {
            using (FileStream f = Open(state, FileMode.Open, FileAccess.Read))
                for (int n; got < b.Length && (n = f.Read(b, got, b.Length - got)) > 0; got += n) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        for (int at = 0; at + Size <= got; at += Size)
        {
            long s = BitConverter.ToInt64(b, at), place = Seconds - 1 - (now - s);
            if (place < 0 || place >= Seconds) continue;
            last[place] = new Sample { Second = s, Cpu = BitConverter.ToSingle(b, at + 8), Memory = BitConverter.ToSingle(b, at + 12), Gpu = BitConverter.ToSingle(b, at + 16) };
        }
        return last;
    }

    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
