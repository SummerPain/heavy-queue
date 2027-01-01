// heavy: the heavy jobs of all projects on this PC in one queue, whatever project, session or script starts them. The user says how
// many run at once and on how many threads (Level.cs, the Load panel). See README.md.
//
// Everything that says "taken" or "waiting" is a file or folder that a live process keeps open and that Windows removes when
// the process ends, for whatever reason. So nothing is left behind by a killed session, and there is no takeover logic
// for our own files (after a power cut a dead ticket can stay; it opens exclusively then, and the next waiter deletes it).
//
// Build: build.cmd (C# 5, the compiler of the .NET Framework that ships with Windows).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class Heavy
{
    const int GaveUp = 75, ParentGone = 76, TimedOut = 124, LowMemory = 137, Usage = 64;
    // In GB of memory. The first number is for a PC with 32 GB or more, a smaller one gets its share.
    static readonly double FloorGB = Math.Min(4, AllGB() / 8);           // a running job is stopped when the PC has less left than this
    public static readonly double MinFreeGB = Math.Min(6, AllGB() / 5);  // a job starts when this much is free, unless it asks for something else
    static readonly double MaxMemGB = Math.Min(16, AllGB() / 2);         // a job is stopped above this, unless it asks for something else
    static readonly double BesideGB = MinFreeGB;                         // a job that starts beside others wants this much more than it asks for
    const double OldLockHours = 6;  // a lock of another tool with no process behind it counts as forgotten after this long

    // ------------------------------------------------------------------ the turn

    static readonly string Home = Environment.GetEnvironmentVariable("HEAVY_HOME")
        ?? Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"tools\heavy");
    public static string State { get { return Path.Combine(Home, "state"); } }
    static string QueueDir { get { return Path.Combine(State, "queue"); } }
    static string TurnFile(int place) { return Path.Combine(State, place == 1 ? "turn.txt" : "turn" + place + ".txt"); }

    static readonly List<IDisposable> held = new List<IDisposable>();
    static bool nested;
    static string turnName, turnLine;
    static DateTime asked, began;

    /// A job that runs or waits.
    public class Asked
    {
        public string Name = "", Reason = "", File = "";   // Reason: why it waits, or what is odd about it while it runs
        public string[] Keys = new string[0];   // what it uses that no other job may use at the same time; none: everything of its project
        public DateTime Since;
        public int Pid, Place;
        public bool Run;   // started by "heavy run", which can stop it
        public bool Measure, First;   // a measurement runs alone. First: nothing else loads the PC, so it goes before the others, not behind them
        public string Called { get { return Name + (Measure ? " (measurement)" : ""); } }

        // The first word, if a colon follows: "Shop v2: page checks" and "Shop: build" are one project.
        string Project { get { int i = Name.IndexOf(':'); return i < 1 ? null : Name.Substring(0, i).Trim().Split(' ')[0].ToLowerInvariant(); } }

        /// May not run beside the other one. A measurement and a name without a project run beside nobody.
        public bool Clashes(Asked o)
        {
            if (Measure || o.Measure || Project == null || o.Project == null || Keys.Intersect(o.Keys, StringComparer.OrdinalIgnoreCase).Any()) return true;
            return Project == o.Project && (Keys.Length == 0 || o.Keys.Length == 0);
        }
    }

    static string[] SplitKeys(string keys) { return (keys ?? "").Split(',').Select(k => k.Trim()).Where(k => k != "").ToArray(); }

    /// Waits for the turn and takes it. For PowerShell scripts that hold the turn themselves (heavy.ps1).
    /// Returns null, or the reason it gave up: after waitMinutes, or with withShell when the shell that started this process ends.
    public static string Enter(string name, double waitMinutes, double minFreeGB, bool withShell, string keys, double minGpuGB, string log, string kind)
    {
        bool measure = IsMeasure(kind);
        Process parent = withShell ? Parent() : null;
        Away.Desktop();   // an error here comes before the turn is taken
        string refused = Enter(name, waitMinutes, minFreeGB, () => parent != null && parent.HasExited, keys, minGpuGB, measure, false);
        if (refused != null || nested) return refused;
        Away.Children(true);
        if (own == IntPtr.Zero) own = Job.Own();
        Attend(own, true, log);
        return null;
    }

    // "measure" or "ordinary"; without it the environment variable HEAVY_KIND, which reaches a script that knows nothing of it.
    static bool IsMeasure(string kind)
    {
        if (string.IsNullOrEmpty(kind)) kind = Environment.GetEnvironmentVariable("HEAVY_KIND");
        if (string.IsNullOrEmpty(kind) || kind == "ordinary") return false;
        if (kind == "measure") return true;
        throw new ArgumentException("the kind of a job is measure or ordinary, not " + kind);
    }

    static IntPtr own;   // the job object this PowerShell process is in once it has held a turn, with everything it starts

    static string Enter(string name, double waitMinutes, double minFreeGB, Func<bool> stop, string keys, double minGpuGB, bool measure, bool run)
    {
        if (held.Count > 0) return null;
        if (InsideATurn())
        {
            nested = true;
            if (measure && !Running().Any(r => r.Measure)) Say("this measurement is inside the turn of an ordinary job, so others may run beside it");
            return null;
        }
        name = Regex.Replace(name.Replace('|', '/'), @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(keys)) keys = Environment.GetEnvironmentVariable("HEAVY_KEY");
        keys = string.Join(",", SplitKeys((keys ?? "").Replace('|', '/')));
        Directory.CreateDirectory(QueueDir);
        asked = AskedBefore() ?? DateTime.Now;
        int pid = Process.GetCurrentProcess().Id;
        string ticket = Path.Combine(QueueDir, asked.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + pid + (measure ? MeasureTicket : Ticket));
        var me = new Asked { Name = name, Keys = SplitKeys(keys), File = Path.GetFileName(ticket), Measure = measure };
        using (var paper = (Held)Opened(ticket, FileMode.CreateNew, FileShare.ReadWrite | FileShare.Delete, FileOptions.DeleteOnClose, Text(me, "")))
        {
            var locks = OtherLocks();
            string said = "";
            int place = 0;
            DateTime end = DateTime.Now.AddMinutes(waitMinutes), looked = DateTime.Now, ran = DateTime.MinValue;   // ran: when something heavy last did
            while (true)
            {
                Level level = Level.Read(State);
                string hinders = null;
                if (measure)
                {
                    Outside.Look(State);
                    hinders = Outside.Hinders(level);
                    if (me.First != (hinders == null)) { me.First = !me.First; paper.Write(Text(me, said)); }   // before it looks at the others
                    if (Running().Count > 0) ran = DateTime.Now;
                }
                string reason = Blocked(me, level.Jobs, hinders);
                if (reason == null && held.Count > 0 && place > 1 && !IsHeld(1)) reason = "moving up";
                if (reason != null && held.Count > 0) { Drop(); locks = OtherLocks(); }
                if (reason == null && held.Count == 0)
                {
                    // A measurement takes every place. So nothing starts beside it, whatever the level says and whoever looks at the same moment.
                    var places = Enumerable.Range(1, Level.MostJobs).Where(p => measure || !IsHeld(p)).Take(measure ? Level.MostJobs : 1).ToList();
                    place = places.FirstOrDefault();
                    foreach (int p in places)
                    {
                        IDisposable turn = TryOpen(TurnFile(p), FileMode.OpenOrCreate, FileShare.Read, FileOptions.None, "");
                        if (turn == null) { place = 0; break; }
                        held.Add(turn); ((Held)turn).Write("");
                    }
                    if (place == 0) { Drop(); reason = "the place is being looked at"; }   // somebody's IsHeld, for a moment
                }
                // The first place holds the locks of the other tools for all.
                if (reason == null && place == 1 && (reason = TakeOthers(locks, name) ?? StrayUnity()) != null) ran = DateTime.Now;
                if (reason == null) reason = NoRoom(minFreeGB, minGpuGB);
                if (reason == null && measure && (DateTime.Now - ran).TotalSeconds < Outside.Calm) reason = "first in the queue, the PC settles after the last job";
                if (reason == null) break;
                if (reason != said) { Say("waiting (" + reason + ")"); said = reason; paper.Write(Text(me, reason)); }
                if (level.Jobs == 0 || hinders != null) end += DateTime.Now - looked;   // the user's pause, game or lock does not count as waiting
                looked = DateTime.Now;
                if (looked >= end) { Drop(); return reason; }
                if (stop()) { Drop(); return "the shell that asked is gone"; }
                Thread.Sleep(1000);
            }
            began = DateTime.Now;
            turnName = name;
            turnLine = string.Join(" | ", new[] { name, "pid " + pid, began.ToString("s"), keys, ((run ? "run " : "") + (measure ? "measure" : "")).Trim() });
            measuring = measure;
            ((Held)held[0]).Write(turnLine);
            Environment.SetEnvironmentVariable("HEAVY_TURN", pid.ToString());
            if (said != "") Say("my turn after " + Span(began - asked));
        }
        return null;
    }

    // The end of a ticket's name. When what is written in it changes, it gets another letter: waiters keep the program they started with.
    const string Ticket = "-n.txt", MeasureTicket = "-a.measure";   // programs from before the measurements read only *.txt and do not wait for one
    static string Text(Asked a, string reason) { return a.Name + "\n" + string.Join(",", a.Keys) + "\n" + reason + "\n" + (a.First ? "first" : ""); }

    // HEAVY_ASKED=2027-01-31T10:08:20: a job that was waiting and had to be started again keeps its place.
    static DateTime? AskedBefore()
    {
        DateTime t;
        return DateTime.TryParseExact(Environment.GetEnvironmentVariable("HEAVY_ASKED") ?? "", "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)
            && t < DateTime.Now && t > DateTime.Now.AddDays(-1) ? t : (DateTime?)null;
    }

    // Why this job cannot start now, or null when it is the next. Every waiter works it out by itself from the same files: in the order of
    // asking, but a job that may not run beside what runs now lets those behind it pass that have nothing to do with it. Only a measurement
    // stands elsewhere (Waiting), and hinders says what keeps it at the end.
    static string Blocked(Asked me, int jobs, string hinders)
    {
        if (jobs == 0) return "paused in the Load panel";
        if (hinders != null) return "at the end of the queue: " + hinders;
        var ahead = Waiting().TakeWhile(t => t.File != me.File).ToList();   // before Running: who starts in between is seen twice, not never
        var running = Running();
        string more = ahead.Count > 0 ? ", " + ahead.Count + " ahead" : "", all = string.Join(", ", running.Select(r => r.Called));
        if (me.Measure && running.Count > 0 && ahead.Count == 0) return "first in the queue, starts when nothing else runs: " + all;
        if (running.Count >= jobs) return "running: " + all + more;
        var stuck = new List<Asked>();
        foreach (Asked a in ahead)
        {
            if (!running.Concat(stuck).Any(a.Clashes)) return "next: " + a.Called + more;
            if (a.Clashes(me)) return "not beside: " + a.Called + ", which goes first" + more;
            stuck.Add(a);
        }
        Asked one = running.FirstOrDefault(me.Clashes);
        return one == null ? null : "not beside: " + one.Called + more;
    }

    // Beside other jobs it takes more: what they use now is not yet the most they will use.
    static string NoRoom(double minFreeGB, double minGpuGB)
    {
        var beside = Running();
        double free = FreeGB(), want = minFreeGB + (beside.Count > 0 ? BesideGB : 0);
        if (free < want) return string.Format(CultureInfo.InvariantCulture, "memory: {0:0.0} GB free, this job wants {1:0.#}", free, want);
        if (beside.Count == 0) return null;
        if (beside.Any(r => (DateTime.Now - r.Since).TotalSeconds < Settle)) return "the last one has just started";
        double gpu = Gpu.FreeGB() ?? minGpuGB;
        return gpu < minGpuGB ? string.Format(CultureInfo.InvariantCulture, "graphics memory: {0:0.0} GB free, this job wants {1:0.#}", gpu, minGpuGB) : null;
    }

    static readonly double Settle = Num(Environment.GetEnvironmentVariable("HEAVY_SETTLE") ?? "60");   // seconds; the checks take 0

    /// Gives the turn back. Safe to call twice, and in a finally.
    public static void Exit()
    {
        if (!nested) Away.Children(false);
        Exit("");
    }

    static void Exit(string code)
    {
        if (nested) { nested = false; return; }
        if (turnName == null) return;
        lock (held) attended++;
        if (spoiled != null) Say("this measurement was " + spoiled + ", take its numbers with care");
        string line = string.Join("\t", new[] {
            began.ToString("s"), turnName, ((int)(began - asked).TotalSeconds).ToString(), ((int)(DateTime.Now - began).TotalSeconds).ToString(),
            code, peak.ToString("0.0", CultureInfo.InvariantCulture) }) + "\r\n";
        for (int i = 0; i < 5; i++)
            try { File.AppendAllText(Path.Combine(State, "history.tsv"), line); break; }
            catch (IOException) { Thread.Sleep(40); }   // another job ends too; the record is a help, never a reason to fail a job
        turnName = null;
        Environment.SetEnvironmentVariable("HEAVY_TURN", null);
        Drop();
    }

    static void Drop()
    {
        if (held.Count > 0) ((Held)held[0]).Write("");
        for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
        held.Clear();
    }

    // Follows the user's level while the job runs, notes how much memory it takes, and marks it when it seems to hang.
    static double usedGB, peak;
    static volatile int attended;
    static bool measuring;
    static string spoiled;   // what came between a measurement and its numbers

    static void Attend(IntPtr job, bool own, string log)
    {
        int turn = ++attended;
        usedGB = peak = 0;
        spoiled = null;
        if (job == IntPtr.Zero) return;
        ulong set = Cores.All, want = Cores.Mask(Level.Read(State).Cores);
        // Inside another turn that one's limit holds for this job too.
        if (!nested && want != set && Job.Limit(job, want)) set = want;
        var watch = new Thread(() =>
        {
            Pulse pulse = nested ? null : new Pulse(job, own, log);
            bool watched = measuring && !nested;
            for (int i = 0; turn == attended; i++)
            {
                Level level = Level.Read(State);
                try
                {
                    if (watched && spoiled == null)
                    {
                        Outside.Look(State);
                        string load = Outside.Now(level);
                        if (load != null) { spoiled = "disturbed at " + DateTime.Now.ToString("HH:mm") + " (" + load + ")"; Mark(turn, pulse, false); }   // told at its end
                    }
                }
                catch (Exception e) { watched = false; if (!own) Say("no longer watching what else loads the PC: " + e.Message); }
                try { if (pulse != null && pulse.Look()) Mark(turn, pulse, !own); }
                catch (Exception e) { pulse = null; if (!own) Say("no longer watching whether it hangs: " + e.Message); }   // never a reason to disturb a job
                ulong now = Cores.Mask(level.Cores);
                if (!nested && now != set && Job.Limit(job, now)) set = now;   // refused: again next time
                History.Note(State);
                if (i % 4 == 0) { usedGB = Job.Pids(job).Sum(p => WorkingSetGB(p)); peak = Math.Max(peak, usedGB); }
                Thread.Sleep(500);
            }
            if (set != Cores.All) Job.Limit(job, Cores.All);   // a PowerShell script lives on after its turn
        });
        watch.IsBackground = true;
        watch.Start();
    }

    static void Mark(int turn, Pulse pulse, bool say)
    {
        string sign = pulse == null ? null : pulse.Sign, mark = string.Join("; ", new[] { sign, spoiled }.Where(s => s != null));
        lock (held) if (turn == attended && held.Count > 0) ((Held)held[0]).Write(turnLine + (mark == "" ? "" : " | " + (sign == null ? DateTime.Now : pulse.Since).ToString("s") + " | " + mark));
        if (say) Say(sign == null ? "the job works again" : "the job is " + pulse.Sign.Replace("{0}", Span(DateTime.Now - pulse.Since)));
    }

    // A job that runs inside a turn may start a script that asks for one too: it has it already.
    static bool InsideATurn()
    {
        string pid = Environment.GetEnvironmentVariable("HEAVY_TURN");
        return !string.IsNullOrEmpty(pid) && Running().Any(r => r.Pid.ToString() == pid);
    }

    static bool IsHeld(int place)
    {
        if (!File.Exists(TurnFile(place))) return false;
        try { new FileStream(TurnFile(place), FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose(); return false; }
        catch (IOException) { return true; }
    }

    public static List<Asked> Running()
    {
        var all = new List<Asked>();
        foreach (int place in Enumerable.Range(1, Level.MostJobs).Where(IsHeld))
        {
            string[] t = Read(TurnFile(place)).Split('|').Select(x => x.Trim()).ToArray();
            DateTime since, odd;
            // Its holder may still wait for memory or another tool's lock; the line is written once the job runs.
            if (t.Length < 3 || !DateTime.TryParseExact(t[2], "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out since)) continue;
            all.Add(new Asked { Place = place, Name = t[0], Pid = int.Parse(t[1].Substring(4)), Since = since, Keys = SplitKeys(t.Length > 3 ? t[3] : ""),
                Run = t.Length > 4 && t[4].StartsWith("run"), Measure = t.Length > 4 && t[4].EndsWith("measure"),
                Reason = t.Length > 6 && DateTime.TryParseExact(t[5], "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out odd) ? t[6].Replace("{0}", Span(DateTime.Now - odd)) : "" });
        }
        return all;
    }

    /// In the order they get their turn: that of asking, with the measurements before all others or behind them.
    public static List<Asked> Waiting()
    {
        return Tickets().Select(t =>
        {
            string[] text = Read(t).Split('\n');
            DateTime since;
            DateTime.TryParseExact(Path.GetFileName(t).PadRight(19).Substring(0, 19), "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out since);
            return new Asked { Name = text[0].Trim(), Keys = SplitKeys(text.Length > 1 ? text[1] : ""), File = Path.GetFileName(t), Since = since,
                Reason = text.Length > 2 ? text[2].Trim() : "", Measure = t.EndsWith(".measure"), First = text.Length > 3 && text[3].Trim() == "first" };
        }).OrderBy(a => !a.Measure ? 1 : a.First ? 0 : 2).ToList();
    }

    static List<string> Tickets()
    {
        var live = new List<string>();
        if (!Directory.Exists(QueueDir)) return live;
        foreach (string t in Directory.GetFiles(QueueDir).OrderBy(x => x, StringComparer.Ordinal))
        {
            try { new FileStream(t, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); File.Delete(t); }  // nobody holds it: left by a power cut
            catch (FileNotFoundException) { }
            catch (IOException) { live.Add(t); }
            catch (UnauthorizedAccessException) { }   // being deleted this moment
        }
        return live;
    }

    // ------------------------------------------------------------------ locks of scripts that do not use heavy yet

    class Other { public string Kind, Path; public bool Done; }

    // locks.txt beside the program: "<kind> <path>" a line. folder: made with mkdir. file: kept open. new: created, deleted at the end.
    // A line "batch-unity" also waits for a batch Unity that no lock and no place knows about.
    static string[] Settings()
    {
        string list = Path.Combine(Home, "locks.txt");
        return File.Exists(list) ? File.ReadAllLines(list) : new string[0];
    }

    static List<Other> OtherLocks()
    {
        return Settings().Select(l => Regex.Match(l, @"^(folder|file|new)\s+(.+?)\s*$")).Where(m => m.Success)
            .Select(m => new Other { Kind = m.Groups[1].Value, Path = m.Groups[2].Value }).ToList();
    }

    // Holds each of them during the turn, so that the scripts that only know their own lock wait for us as well.
    static string TakeOthers(List<Other> locks, string name)
    {
        foreach (Other o in locks)
        {
            if (o.Done || !Directory.Exists(Path.GetDirectoryName(o.Path))) continue;
            string text = "heavy | " + name + " | from " + DateTime.Now.ToString("HH:mm");
            IDisposable got = o.Kind == "folder" ? HeldFolder.Take(o.Path)
                : o.Kind == "file" ? TryOpen(o.Path, FileMode.OpenOrCreate, FileShare.Read, FileOptions.None, text)
                : TryOpen(o.Path, FileMode.CreateNew, FileShare.ReadWrite | FileShare.Delete, FileOptions.DeleteOnClose, text);
            if (got != null) { held.Add(got); o.Done = true; continue; }
            if (o.Kind == "folder" && RunnerIsDead(o.Path)) { MoveAside(o.Path); return "clearing the lock of a dead run"; }
            if (o.Kind != "file" && Forgotten(o)) { Say("ignoring a forgotten lock: " + o.Path + " (" + Owner(o) + ")"); o.Done = true; continue; }
            return "another tool: " + Owner(o);
        }
        return null;
    }

    static string Owner(Other o)
    {
        string t = Read(o.Kind == "folder" ? Path.Combine(o.Path, "owner.txt") : o.Path).Trim();
        t = Regex.Replace(t.Split('\n')[0].Trim(), @"^runner=\d+( \w+=\d+)? ", "");
        return t == "" ? Path.GetFileName(o.Path) : t.Length > 110 ? t.Substring(0, 110) + "..." : t;
    }

    static bool Forgotten(Other o)
    {
        string owner = Path.Combine(o.Path, "owner.txt");
        if (o.Kind == "folder" && Read(owner).Contains("runner=")) return false;   // its process is alive, or it was just cleared
        try { return (DateTime.Now - (o.Kind == "folder" ? Directory.GetCreationTime(o.Path) : File.GetLastWriteTime(o.Path))).TotalHours > OldLockHours; }
        catch (IOException) { return false; }
    }

    // A folder whose owner.txt names the script that made it, "runner=<pid>", and maybe the program it started, "<program>=<pid>", is dead
    // once neither runs. Windows gives numbers out again, so the script has to be older than the folder and the program has to have its name.
    static bool RunnerIsDead(string folder)
    {
        Match m = Regex.Match(Read(Path.Combine(folder, "owner.txt")), @"runner=(\d+)(?: (\w+)=(\d+))?");
        if (!m.Success) return false;
        DateTime made = Directory.GetCreationTime(folder);
        try { if (Process.GetProcessById(int.Parse(m.Groups[1].Value)).StartTime <= made) return false; }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { return false; }   // a process we may not look at is not a dead one
        if (!m.Groups[2].Success) return true;
        try { return !string.Equals(Process.GetProcessById(int.Parse(m.Groups[3].Value)).ProcessName, m.Groups[2].Value, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    // Moved first, so of two waiters only one clears it.
    static void MoveAside(string folder)
    {
        string aside = folder + ".stale-" + Process.GetCurrentProcess().Id;
        try { Directory.Move(folder, aside); Directory.Delete(aside, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // A batch Unity that no lock knows about. Import workers of an open Editor carry -batchMode too and do not count.
    static string StrayUnity()
    {
        if (Process.GetProcessesByName("Unity").Length == 0 || !Settings().Any(l => l.Trim() == "batch-unity")) return null;
        var ours = new HashSet<int>(Running().SelectMany(r => Job.PidsOf(r.Pid)));   // those of the other places
        using (var found = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='Unity.exe'").Get())
            foreach (ManagementObject p in found)
            {
                string line = (p["CommandLine"] as string) ?? "";
                if (ours.Contains(Convert.ToInt32(p["ProcessId"]))) continue;
                if (line.IndexOf("-batchmode", StringComparison.OrdinalIgnoreCase) >= 0 && line.IndexOf("AssetImportWorker", StringComparison.OrdinalIgnoreCase) < 0)
                    return "a Unity run outside the queue, process " + p["ProcessId"];
            }
        return null;
    }

    // ------------------------------------------------------------------ heavy run

    static int Run(string name, string keys, double wait, double minutes, double minFree, double minGpu, double maxMem, string cwd, string log, bool detached, bool measure, string line)
    {
        Process parent = detached ? null : Parent();
        Func<bool> parentGone = () => parent != null && parent.HasExited;
        string refused = Enter(name, wait, minFree, parentGone, keys, minGpu, measure, true);
        if (refused != null)
        {
            Say("nothing was run: " + refused);
            return parentGone() ? ParentGone : GaveUp;
        }
        string code = "error";
        try
        {
            IntPtr job = Job.Create();
            Attend(job, false, log);
            DateTime start = DateTime.Now, looked = start;
            IntPtr process = Job.Start(job, line, cwd);
            string why = null; int result, low = 0; double worked = 0;
            for (int tick = 1; !Job.Ended(process, 500, out result); tick++)
            {
                // On fewer threads its time runs slower, down to a quarter: turning the level down must not end a job.
                worked += (DateTime.Now - looked).TotalMinutes * Math.Max(0.25, (double)Level.Read(State).Cores / Cores.Count);
                looked = DateTime.Now;
                if (parentGone()) { why = "the shell that started it is gone"; result = ParentGone; }
                else if (worked >= minutes) { why = "it ran past " + minutes.ToString(CultureInfo.InvariantCulture) + " min"; result = TimedOut; }
                else if (tick % 4 == 0)
                {
                    double gb = usedGB, free = FreeGB();
                    // The last one that started gives way; after it the next, if that did not help.
                    low = free < FloorGB && (nested || Running().Where(r => r.Run).OrderBy(r => r.Since).Select(r => r.Pid).LastOrDefault() == Process.GetCurrentProcess().Id) ? low + 1 : 0;
                    if (gb > maxMem) why = string.Format(CultureInfo.InvariantCulture, "it uses {0:0.0} GB, over its {1:0.#}", gb, maxMem);
                    else if (low > 1) why = string.Format(CultureInfo.InvariantCulture, "the PC has {0:0.0} GB left", free);
                    if (why != null) result = LowMemory;
                }
                if (why != null) break;
            }
            if (why != null) { Say("stopped: " + why); Tail(log); }
            else
            {
                // Helpers often need a moment to go by themselves; whatever is left after that is ended with the job.
                for (int i = 0; i < 6 && Job.Pids(job).Count > 0; i++) Thread.Sleep(500);
                var left = Job.Pids(job).Select(Name).Where(n => n != null && n != "conhost").ToList();
                if (left.Count > 0) Say("ended what the job left running: " + string.Join(", ", left.Distinct()));
            }
            Job.End(job);
            code = result.ToString();
            Say(string.Format(CultureInfo.InvariantCulture, "exit {0} after {1}, {2:0.0} GB at most", code, Span(DateTime.Now - start), peak));
            return result;
        }
        finally { Exit(code); }
    }

    static void Tail(string log)
    {
        if (log == null || !File.Exists(log)) return;
        var lines = Read(log).Split('\n');
        foreach (string l in lines.Skip(Math.Max(0, lines.Length - 16))) Console.WriteLine("  " + l.TrimEnd());
    }

    static string Name(int pid) { try { return Process.GetProcessById(pid).ProcessName; } catch (ArgumentException) { return null; } catch (InvalidOperationException) { return null; } }
    static double WorkingSetGB(int pid) { try { return Process.GetProcessById(pid).WorkingSet64 / 1073741824.0; } catch (ArgumentException) { return 0; } catch (InvalidOperationException) { return 0; } }

    // CreateProcess would take "bash" for the Linux one in System32, and cannot start a .ps1.
    static string Resolve(string line)
    {
        Match m = Regex.Match(line, "^(?:\"([^\"]+)\"|(\\S+))");
        string exe = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, rest = line.Substring(m.Length);
        if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
            return "powershell -NoProfile -ExecutionPolicy Bypass -File \"" + exe + "\"" + rest;
        if (Regex.IsMatch(exe, @"^bash(\.exe)?$", RegexOptions.IgnoreCase))
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Concat(new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\bin") }))
            {
                if (dir.Trim() == "" || dir.IndexOf(@"\Windows", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string at = Path.Combine(dir.Trim().Trim('"'), "bash.exe");
                if (File.Exists(at)) return "\"" + at + "\"" + rest;
            }
        return line;
    }

    // ------------------------------------------------------------------ heavy status

    static int Status(bool json)
    {
        bool runs = IsHeld(1);
        var running = Running();
        var waiting = Waiting();
        var others = new List<string[]>();
        if (!running.Any(r => r.Place == 1))
            foreach (Other o in OtherLocks())
            {
                bool there = o.Kind == "folder" ? Directory.Exists(o.Path) : File.Exists(o.Path);
                if (o.Kind == "file" && there)
                    try { new FileStream(o.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose(); there = false; } catch (IOException) { }
                // Held by the first in the queue while it waits for the next one: not another tool's.
                bool ours = Read(o.Path).StartsWith("heavy |") || (runs && o.Kind == "folder" && !File.Exists(Path.Combine(o.Path, "owner.txt")));
                if (there && !ours) others.Add(new[] { o.Path, Owner(o), Forgotten(o) && o.Kind != "file" ? "forgotten" : "held" });
            }
        Level level = Level.Read(State);
        if (json)
        {
            Func<Asked, string> show = a => "{\"name\":" + J(a.Name) + ",\"since\":" + J(a.Since.ToString("s")) + ",\"keys\":" + J(string.Join(",", a.Keys)) + ",\"kind\":" + J(a.Measure ? "measure" : "ordinary") + ",\"why\":" + J(a.Reason) + "}";
            Console.WriteLine("{\"running\":" + (running.Count == 0 ? "null" : show(running[0])) + ",\"runs\":[" + string.Join(",", running.Select(show))
                + "],\"waiting\":[" + string.Join(",", waiting.Select(show))
                + "],\"others\":[" + string.Join(",", others.Select(o => "{\"lock\":" + J(o[0]) + ",\"owner\":" + J(o[1]) + ",\"state\":" + J(o[2]) + "}"))
                + "],\"locked\":" + (Outside.Locked ? "true" : "false") + ",\"auto\":" + J(level.Why) + ",\"jobs\":" + level.Jobs + ",\"cores\":" + level.Cores + ",\"freeGB\":" + FreeGB().ToString("0.0", CultureInfo.InvariantCulture) + "}");
            return 0;
        }
        Console.WriteLine("level: " + level + " (the user's, set in the Load panel)");
        if (Outside.Locked) Console.WriteLine("measurements: locked, none starts (the user's, set in the Load panel)");
        if (running.Count == 0) Console.WriteLine("running: nothing from the queue");
        foreach (Asked r in running) Console.WriteLine("running: " + r.Called + ", since " + r.Since.ToString("s") + (r.Reason == "" ? "" : "  (! " + r.Reason + ")"));
        foreach (Asked w in waiting) Console.WriteLine("waiting: " + w.Called + ", since " + w.Since.ToString("s") + (w.Reason == "" ? "" : "  (" + w.Reason + ")"));
        foreach (var o in others) Console.WriteLine((o[2] == "held" ? "other tool: " : "forgotten lock: ") + o[1] + "  [" + o[0] + "]");
        Console.WriteLine("free memory: " + FreeGB().ToString("0.0", CultureInfo.InvariantCulture) + " GB");
        return 0;
    }

    static string J(string s)
    {
        var b = new StringBuilder("\"");
        foreach (char c in s ?? "") b.Append(c == '"' || c == '\\' ? "\\" + c : c < ' ' ? " " : c.ToString());
        return b.Append('"').ToString();
    }

    // ------------------------------------------------------------------ command line

    static string Help { get { return string.Format(CultureInfo.InvariantCulture, HelpText, MaxMemGB, MinFreeGB); } }
    const string HelpText =
        "heavy run --name \"<project: what>\" [options] -- <program> [arguments]   wait for the turn, run it, give the turn back\n" +
        "  --minutes N     stop the job after N minutes (40)          --wait N      give up waiting after N minutes (120)\n" +
        "  --max-mem GB    stop the job above this much memory ({0:0.#})   --min-free GB wait until this much is free ({1:0.#})\n" +
        "  --log FILE      print its last lines when the job is stopped, say when it no longer grows   --cwd DIR\n" +
        "  --detached      keep going when the shell that started it ends\n" +
        "  --key A,B       what it uses alone (a mirror, a port): lets it run beside other jobs of its project that name other keys\n" +
        "  --min-gpu GB    beside other jobs, wait until this much graphics memory is free (4); 0 for a job that draws nothing\n" +
        "  --kind measure  a measurement of speed: runs alone whatever the level says, and only while nothing else loads the PC\n" +
        "heavy status [--json]   the level, what runs and whether it seems to hang, who waits and why, which other locks are held\n" +
        "heavy level [JOBS [THREADS] | auto]   shows or sets how much may run; only the user decides that\n" +
        "Exit code: the program's own; 75 gave up waiting, 76 the shell is gone, 124 too long, 137 memory.";

    public static int Main(string[] args)
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            if (args.Length > 0 && args[0] == "status") return Status(args.Contains("--json"));
            if (args.Length > 0 && args[0] == "level")
            {
                if (args.Length > 1 && args[1] == "auto") Presence.Now(State).Write(State);
                else if (args.Length > 1) Level.Of(int.Parse(args[1]), args.Length > 2 ? int.Parse(args[2]) : Level.Read(State).Cores).Write(State);
                Console.WriteLine(Level.Read(State));
                return 0;
            }
            if (args.Length == 0 || args[0] != "run") { Console.WriteLine(Help); return Usage; }
            string name = null, keys = null, cwd = null, log = null, kind = null, line = AfterDashes(Environment.CommandLine);
            double wait = 120, minutes = 40, maxMem = MaxMemGB, minFree = MinFreeGB, minGpu = 4;
            bool detached = false;
            for (int i = 1; i < args.Length && args[i] != "--"; i++)
                switch (args[i])
                {
                    case "--name": name = args[++i]; break;
                    case "--cwd": cwd = args[++i]; break;
                    case "--log": log = args[++i]; break;
                    case "--wait": wait = Num(args[++i]); break;
                    case "--minutes": minutes = Num(args[++i]); break;
                    case "--max-mem": maxMem = Num(args[++i]); break;
                    case "--min-free": minFree = Num(args[++i]); break;
                    case "--min-gpu": minGpu = Num(args[++i]); break;
                    case "--key": keys = args[++i]; break;
                    case "--detached": detached = true; break;
                    case "--kind": kind = args[++i]; break;
                    default: Console.WriteLine("heavy: unknown option " + args[i] + "\n" + Help); return Usage;
                }
            if (name == null || string.IsNullOrEmpty(line)) { Console.WriteLine("heavy: --name and a command after -- are needed\n" + Help); return Usage; }
            bool measure;
            try { measure = IsMeasure(kind); }
            catch (ArgumentException e) { Console.WriteLine("heavy: " + e.Message + "\n" + Help); return Usage; }
            return Run(name, keys, wait, minutes, minFree, minGpu, maxMem, cwd, log, detached, measure, Resolve(line));
        }
        catch (Win32Exception e) { Say("could not start it: " + e.Message); return 1; }
    }

    static double Num(string s) { return double.Parse(s, CultureInfo.InvariantCulture); }

    // The command exactly as it was written, quotes included: everything after the first bare -- .
    static string AfterDashes(string raw)
    {
        bool quoted = false;
        for (int i = 0; i + 3 < raw.Length; i++)
        {
            if (raw[i] == '"') quoted = !quoted;
            if (!quoted && raw[i] == ' ' && raw[i + 1] == '-' && raw[i + 2] == '-' && raw[i + 3] == ' ') return raw.Substring(i + 4).Trim();
        }
        return null;
    }

    // ------------------------------------------------------------------ small things

    static void Say(string text) { Console.WriteLine("heavy: " + text); Console.Out.Flush(); }
    static string Span(TimeSpan t) { return t.TotalSeconds < 90 ? (int)t.TotalSeconds + " s" : (int)t.TotalMinutes + " min"; }

    internal static string Read(string path)
    {
        try { using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) return r.ReadToEnd(); }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    static IDisposable Opened(string path, FileMode mode, FileShare share, FileOptions options, string text)
    {
        var h = new Held { File = new FileStream(path, mode, FileAccess.ReadWrite, share, 4096, options) };
        if (text != "") h.Write(text);
        return h;
    }

    static IDisposable TryOpen(string path, FileMode mode, FileShare share, FileOptions options, string text)
    {
        try { return Opened(path, mode, share, options, text); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    class Held : IDisposable
    {
        public FileStream File;
        public void Write(string text)
        {
            byte[] b = new UTF8Encoding(false).GetBytes(text);
            File.Position = 0; File.Write(b, 0, b.Length); File.SetLength(b.Length); File.Flush();   // never empty in between, others read it
        }
        public void Dispose() { File.Dispose(); }
    }

    // An empty folder that disappears with its handle.
    class HeldFolder : IDisposable
    {
        IntPtr handle;
        public static HeldFolder Take(string path)
        {
            if (!CreateDirectory(path, IntPtr.Zero)) return null;
            // DELETE; share all; OPEN_EXISTING; BACKUP_SEMANTICS (needed for a folder) | DELETE_ON_CLOSE
            IntPtr h = CreateFile(path, 0x10000, 7, IntPtr.Zero, 3, 0x02000000 | 0x04000000, IntPtr.Zero);
            if (h == new IntPtr(-1)) { Directory.Delete(path); return null; }
            return new HeldFolder { handle = h };
        }
        public void Dispose() { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateDirectory(string path, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);

    public static double AllGB()
    {
        var m = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
        GlobalMemoryStatusEx(ref m);
        return m.TotalPhys / 1073741824.0;
    }

    // The smaller of free physical and free commit memory.
    public static double FreeGB()
    {
        var m = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
        GlobalMemoryStatusEx(ref m);
        return Math.Min(m.AvailPhys, m.AvailPage) / 1073741824.0;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct ProcessBasic { public IntPtr Exit, Peb, Affinity, Priority, Id, ParentId; }
    [DllImport("ntdll.dll")] internal static extern int NtQueryInformationProcess(IntPtr process, int kind, ref ProcessBasic info, int size, IntPtr got);

    static Process Parent()
    {
        var b = new ProcessBasic();
        Process me = Process.GetCurrentProcess();
        if (NtQueryInformationProcess(me.Handle, 0, ref b, Marshal.SizeOf(typeof(ProcessBasic)), IntPtr.Zero) != 0) return null;
        try { Process p = Process.GetProcessById(b.ParentId.ToInt32()); return p.StartTime <= me.StartTime && p.Handle != IntPtr.Zero ? p : null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }
}

/// A desktop that is never shown, for everything a job starts. Windows keeps the focus apart for
/// each desktop, so nothing there can take it from the user's game or editor. A hidden window is not enough: a batch-mode Unity still
/// takes the focus when it starts.
static class Away
{
    static IntPtr desktop, name, length0, buffer0;

    public static string Desktop()
    {
        // Never closed: it lasts as long as this process and the programs on it. 0x10000000: GENERIC_ALL.
        if (desktop == IntPtr.Zero) desktop = CreateDesktop("heavy", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        return @"WinSta0\heavy";
    }

    /// Sends what this process starts from now on there too, or back to where it went before. For scripts that hold the turn
    /// themselves: they start programs without naming a desktop, and Windows then takes the name from this process's own start
    /// parameters. No call changes that name, so it is written there directly, after a check that the field is where we expect it.
    public static void Children(bool away)
    {
        if (away == (name != IntPtr.Zero)) return;
        IntPtr field = DesktopField();
        if (field == IntPtr.Zero) { Console.WriteLine("heavy: could not move this script's programs off the shown desktop, they can take the focus"); return; }
        if (away)
        {
            string path = Desktop();
            length0 = Marshal.ReadIntPtr(field); buffer0 = Marshal.ReadIntPtr(field, 8);
            name = Marshal.StringToHGlobalUni(path);
            Marshal.WriteIntPtr(field, 8, name);
            Marshal.WriteIntPtr(field, new IntPtr(path.Length * 2 | (path.Length * 2 + 2) << 16));   // UNICODE_STRING: Length, MaximumLength
        }
        else
        {
            Marshal.WriteIntPtr(field, length0); Marshal.WriteIntPtr(field, 8, buffer0);
            Marshal.FreeHGlobal(name); name = IntPtr.Zero;
        }
    }

    // PEB.ProcessParameters.DesktopInfo of a 64-bit process. GetStartupInfo returns the same text pointer, which proves the place.
    static IntPtr DesktopField()
    {
        var b = new Heavy.ProcessBasic();
        if (IntPtr.Size != 8 || Heavy.NtQueryInformationProcess(Process.GetCurrentProcess().Handle, 0, ref b, Marshal.SizeOf(b), IntPtr.Zero) != 0) return IntPtr.Zero;
        IntPtr field = IntPtr.Add(Marshal.ReadIntPtr(b.Peb, 0x20), 0xC0), startup = Marshal.AllocHGlobal(104);
        try { GetStartupInfo(startup); return Marshal.ReadIntPtr(startup, 16) == Marshal.ReadIntPtr(field, 8) ? field : IntPtr.Zero; }
        finally { Marshal.FreeHGlobal(startup); }
    }

    /// The title and text of a message window that one of these processes shows there, where nobody can answer it. Null when there is none.
    public static string MessageOf(HashSet<int> pids)
    {
        string found = null;
        EnumDesktopWindows(desktop, (w, x) =>
        {
            int pid;
            if (!IsWindowVisible(w) || GetWindowThreadProcessId(w, out pid) == 0 || !pids.Contains(pid)) return true;
            var kind = new StringBuilder(64);
            GetClassName(w, kind, 64);
            if (kind.ToString() != "#32770") return true;   // the class of every dialog of Windows
            string title = TextOf(w), text = "";
            EnumChildWindows(w, (c, y) => { string t = TextOf(c); if (t.Length > text.Length) text = t; return true; }, IntPtr.Zero);
            found = "\"" + title + (text == "" ? "" : ": " + (text.Length > 200 ? text.Substring(0, 200) + "..." : text)) + "\"";
            return false;
        }, IntPtr.Zero);
        return found;
    }

    static string TextOf(IntPtr window)
    {
        var text = new StringBuilder(1024); IntPtr got;
        return SendMessageTimeout(window, 0xD, new IntPtr(1024), text, 2, 200, out got) == IntPtr.Zero ? "" : text.ToString().Trim();   // WM_GETTEXT, unless it hangs
    }

    delegate bool Each(IntPtr window, IntPtr x);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desktop, Each each, IntPtr x);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr window, Each each, IntPtr x);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int room);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr w, StringBuilder text, int how, int ms, out IntPtr got);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern void GetStartupInfo(IntPtr startup);
}

/// A Windows job object: everything the program starts belongs to it, at below-normal
/// priority, and all of it ends when the job is closed, also when this process is killed.
static class Job
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Startup { public int Size; public string Reserved, Desktop, Title; public int X, Y, W, H, Cols, Rows, Fill, Flags; public short Show, Size2; public IntPtr Data, In, Out, Err; }
    [StructLayout(LayoutKind.Sequential)] struct Started { public IntPtr Process, Thread; public uint Id, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] struct Basic { public long T0, T1; public uint Flags; public UIntPtr Min, Max; public uint Count; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] struct Extended { public Basic Basic; public ulong I0, I1, I2, I3, I4, I5; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenJobObject(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int kind, ref Extended info, int size, IntPtr got);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int kind, ref Extended info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int kind, IntPtr info, int size, IntPtr got);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string exe, StringBuilder line, IntPtr a, IntPtr b, bool inherit, uint flags, IntPtr env, string cwd, ref Startup s, out Started p);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);

    // Named after the process that holds the turn, so that others can see which processes belong to it.
    static string NameOf(int holder) { return @"Local\heavy-" + holder; }

    /// The job object of a PowerShell script that holds the turn itself: the script is in it, and so is all it starts from now on.
    /// It ends nothing. Zero when Windows refuses; then the script runs as before, without the level's threads.
    public static IntPtr Own()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, NameOf(Process.GetCurrentProcess().Id));
        if (job != IntPtr.Zero && AssignProcessToJobObject(job, GetCurrentProcess())) return job;
        Console.WriteLine("heavy: the threads of this script cannot be limited: " + new Win32Exception().Message);
        return IntPtr.Zero;
    }

    /// The threads its processes may use, those that run already included.
    public static bool Limit(IntPtr job, ulong threads)
    {
        var info = new Extended();
        if (!QueryInformationJobObject(job, 9, ref info, Marshal.SizeOf(info), IntPtr.Zero)) return false;
        info.Basic.Flags |= 0x10;   // AFFINITY
        info.Basic.Affinity = new UIntPtr(threads);
        return SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(info));
    }

    /// The processes of a holder's job, none when Windows refused its job object (Own).
    public static List<int> PidsOf(int holder)
    {
        IntPtr job = OpenJobObject(0x4, false, NameOf(holder));   // JOB_OBJECT_QUERY
        if (job == IntPtr.Zero) return new List<int>();
        try { return Pids(job); }
        finally { CloseHandle(job); }
    }

    public static IntPtr Create()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, NameOf(Process.GetCurrentProcess().Id));
        var info = new Extended();
        info.Basic.Flags = 0x2000 | 0x20;   // KILL_ON_JOB_CLOSE | PRIORITY_CLASS
        info.Basic.Priority = 0x4000;       // BELOW_NORMAL_PRIORITY_CLASS
        if (!SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(info))) throw new Win32Exception();
        return job;
    }

    public static IntPtr Start(IntPtr job, string line, string cwd)
    {
        var s = new Startup { Size = Marshal.SizeOf(typeof(Startup)), Desktop = Away.Desktop(), Flags = 0x100, In = GetStdHandle(-10), Out = GetStdHandle(-11), Err = GetStdHandle(-12) };
        foreach (IntPtr h in new[] { s.In, s.Out, s.Err }) SetHandleInformation(h, 1, 1);   // the program writes where we write
        Started p;
        // CREATE_SUSPENDED | CREATE_NO_WINDOW: it runs only once it is in the job, so nothing it starts can be missed.
        if (!CreateProcess(null, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, true, 0x4 | 0x08000000, IntPtr.Zero, cwd, ref s, out p)) throw new Win32Exception();
        if (!AssignProcessToJobObject(job, p.Process)) { var e = new Win32Exception(); TerminateProcess(p.Process, 1); throw e; }
        ResumeThread(p.Thread);
        return p.Process;
    }

    public static bool Ended(IntPtr process, uint ms, out int code)
    {
        code = 0;
        return WaitForSingleObject(process, ms) == 0 && GetExitCodeProcess(process, out code);
    }

    public static List<int> Pids(IntPtr job)
    {
        const int room = 1024;
        int size = 8 + room * IntPtr.Size;
        IntPtr b = Marshal.AllocHGlobal(size);
        try
        {
            var pids = new List<int>();
            if (!QueryInformationJobObject(job, 3, b, size, IntPtr.Zero)) return pids;   // JobObjectBasicProcessIdList
            int n = Marshal.ReadInt32(b, 4);
            for (int i = 0; i < n; i++) pids.Add(Marshal.ReadIntPtr(b, 8 + i * IntPtr.Size).ToInt32());
            return pids;
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    /// Seconds of processor and KB read, written and sent by everything that ran in it so far.
    public static void Used(IntPtr job, out double seconds, out double kilobytes)
    {
        const int size = 96;   // JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION
        seconds = kilobytes = 0;
        IntPtr b = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, 8, b, size, IntPtr.Zero)) return;
            seconds = (Marshal.ReadInt64(b, 0) + Marshal.ReadInt64(b, 8)) / 1e7;
            kilobytes = (Marshal.ReadInt64(b, 72) + Marshal.ReadInt64(b, 80) + Marshal.ReadInt64(b, 88)) / 1024.0;
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    public static void End(IntPtr job) { TerminateJobObject(job, 1); }
}
