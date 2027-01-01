// The level Auto: what the user does at the PC decides how much may run. A game or anything that fills the screen: Quiet. Nobody touched
// the PC for ten minutes: Full. Otherwise Normal. Nobody is in charge here either: each program that needs the level looks for itself.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

public static class Presence
{
    const double AwayMinutes = 10;

    static readonly object one = new object();
    static Level last;
    static DateTime looked;

    public static Level Now(string state)
    {
        lock (one)
        {
            if (last == null || Math.Abs((DateTime.Now - looked).TotalSeconds) > 3) { last = Decide(state); looked = DateTime.Now; }
            return new Level { Jobs = last.Jobs, Cores = last.Cores, Auto = true, Why = last.Why };
        }
    }

    static Level Decide(string state)
    {
        string front = null, open = null;   // the game in front, and one that is open anywhere
        double idle = IdleMinutes();
        if (!Pretended(state, ref front, ref open, ref idle)) Look(Path.Combine(state, @"..\games.txt"), out front, out open);
        // A game in front counts even when nothing is pressed: a gamepad does not show as input.
        if (front != null) return Of(1, Level.Few, front + " is in front");
        if (idle >= AwayMinutes) return Of(3, Cores.Count, "nobody at the PC for " + (int)idle + " min");
        if (open != null) return Of(1, Level.Few, open + " is open");
        return Of(1, Cores.Count, "no game is open");
    }

    static Level Of(int jobs, int cores, string why) { Level l = Level.Of(jobs, cores); l.Why = why; return l; }

    /// The game or the full screen that Auto steps back for, null when there is none.
    public static string Game(string state)
    {
        string front = null, open = null;
        double idle = 0;
        if (!Pretended(state, ref front, ref open, ref idle)) Look(Path.Combine(state, @"..\games.txt"), out front, out open);
        return front != null ? front + " is in front" : open != null ? open + " is open" : null;
    }

    /// For the checks: state\pretend.txt in a home of their own, "front Chess", "open Chess", "busy film", "away 12" or "here".
    public static string Pretend(string state)
    {
        string file = Path.Combine(state, "pretend.txt");
        if (Environment.GetEnvironmentVariable("HEAVY_HOME") == null || !File.Exists(file)) return null;
        return Heavy.Read(file).Trim();
    }

    static bool Pretended(string state, ref string front, ref string open, ref double idle)
    {
        string what = Pretend(state);
        if (what == null) return false;
        string[] t = what.Split(' ');
        idle = t[0] == "away" ? double.Parse(t[1]) : 0;
        if (t[0] == "front") front = t[1];
        if (t[0] == "open") open = t[1];
        return true;
    }

    // ------------------------------------------------------------------ games

    // games.txt: a line is a part of a program's path; "not" before it takes programs out again. Without a backslash it is looked for in the
    // file name only. Case does not matter.
    static bool IsGame(string path, string[] lines)
    {
        string name = Path.GetFileName(path);
        Func<string, bool> fits = part => (part.Contains('\\') ? path : name).IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        return lines.Any(l => !l.StartsWith("not ") && fits(l)) && !lines.Any(l => l.StartsWith("not ") && fits(l.Substring(4).Trim()));
    }

    // The game's folder when it has one of the usual places, else the program's name.
    static string Title(string path)
    {
        Match m = Regex.Match(path, @"\\(?:steamapps\\common|(?:Epic |GOG |Riot |EA |Xbox)?Games)\\([^\\]+)\\", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(path);
    }

    static readonly string[] shell = { "explorer.exe", "LockApp.exe", "LogonUI.exe", "SearchHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe" };

    static void Look(string list, out string front, out string open)
    {
        string[] lines = new string[0];
        try { lines = File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l != "" && !l.StartsWith("#")).ToArray(); }
        catch (IOException) { }
        IntPtr first = GetForegroundWindow();
        string inFront = PathOf(first);
        front = inFront == null ? null : IsGame(inFront, lines) ? Title(inFront)
            : FillsTheScreen(first) && !shell.Contains(Path.GetFileName(inFront), StringComparer.OrdinalIgnoreCase) && !inFront.EndsWith(".scr", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(inFront) + " (full screen)" : null;
        var programs = new HashSet<int>();
        // The user's desktop by name: a job's own games are on another one, and so may this program be.
        IntPtr desktop = OpenDesktop("Default", 0, false, 0x41);   // READOBJECTS | ENUMERATE
        if (desktop != IntPtr.Zero)
        {
            EnumDesktopWindows(desktop, (w, x) => { int pid; if (IsWindowVisible(w) && GetWindowThreadProcessId(w, out pid) != 0) programs.Add(pid); return true; }, IntPtr.Zero);
            CloseDesktop(desktop);
        }
        string game = programs.Select(PathOf).FirstOrDefault(p => p != null && IsGame(p, lines));
        open = game == null ? null : Title(game);
    }

    static bool FillsTheScreen(IntPtr window)
    {
        Rect r; var m = new Monitor { Size = Marshal.SizeOf(typeof(Monitor)) };
        return GetWindowRect(window, out r) && GetMonitorInfo(MonitorFromWindow(window, 2), ref m) && r.L <= m.All.L && r.T <= m.All.T && r.R >= m.All.R && r.B >= m.All.B
            && !(m.Work.Equals(m.All) && IsZoomed(window));   // a maximised window on a screen without a taskbar is an ordinary one
    }

    static double IdleMinutes()
    {
        var i = new Input { Size = 8 };
        return GetLastInputInfo(ref i) ? unchecked((uint)Environment.TickCount - i.Time) / 60000.0 : 0;
    }

    static string PathOf(IntPtr window)
    {
        int pid;
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out pid) != 0 ? PathOf(pid) : null;
    }

    // Asks Windows by number and opens no handle to the program: games with an anti-cheat driver are left alone.
    static string PathOf(int pid)
    {
        const int room = 2048;
        IntPtr text = Marshal.AllocHGlobal(room);
        try
        {
            var q = new ProcessName { Id = new IntPtr(pid), Room = room, Text = text };
            if (NtQuerySystemInformation(88, ref q, Marshal.SizeOf(q), IntPtr.Zero) != 0) return null;   // SystemProcessIdInformation
            string path = Marshal.PtrToStringUni(text, q.Length / 2);
            foreach (var d in Drives()) if (path.StartsWith(d.Value + "\\", StringComparison.OrdinalIgnoreCase)) return d.Key + path.Substring(d.Value.Length);
            return path;
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    static Dictionary<string, string> drives;

    static Dictionary<string, string> Drives()   // "Z:" and what Windows calls it inside
    {
        if (drives != null) return drives;
        var all = new Dictionary<string, string>();
        foreach (string d in Environment.GetLogicalDrives())
        {
            var name = new StringBuilder(500);
            if (QueryDosDevice(d.Substring(0, 2), name, 500) != 0) all[d.Substring(0, 2)] = name.ToString();
        }
        return drives = all;
    }

    delegate bool Each(IntPtr window, IntPtr x);
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct Monitor { public int Size; public Rect All, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Size, Time; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessName { public IntPtr Id; public ushort Length, Room; public IntPtr Text; }
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int kind, ref ProcessName q, int size, IntPtr got);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int QueryDosDevice(string drive, StringBuilder name, int room);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref Monitor m);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref Input i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desktop, Each each, IntPtr x);
}
