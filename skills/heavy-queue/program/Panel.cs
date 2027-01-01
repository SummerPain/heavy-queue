// The Load panel: the user sets here how much the heavy jobs of all sessions may take, and sees what runs and why the others wait.
// It only writes state\level.txt; the queue itself follows that file, so the level stays when the panel is closed.
//   load.exe                      the window
//   load.exe --shot FILE [NAME…]  for checks: no window, presses the buttons NAME ("Fast", "1 h", "Lock"), puts the mouse on piece N of the curves
//                                 ("at=N"), waits two seconds and saves a picture
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

public class Row
{
    public string Name { get; set; }
    public string Time { get; set; }
    public string Detail { get; set; }
    public string Warning { get; set; }   // it seems to hang, or it is a measurement that was disturbed
    public bool Measure { get; set; }
    public bool HasWarning { get { return !string.IsNullOrEmpty(Warning); } }
    public bool HasDetail { get { return !string.IsNullOrEmpty(Detail); } }
    public override bool Equals(object o) { var r = o as Row; return r != null && r.Name == Name && r.Time == Time && r.Detail == Detail && r.Warning == Warning && r.Measure == Measure; }
    public override int GetHashCode() { return (Name ?? "").GetHashCode(); }
}

public class Panel
{
    static readonly Dictionary<string, Func<Level>> presets = new Dictionary<string, Func<Level>>
    {
        { "Auto", () => Presence.Now(Heavy.State) }, { "Pause", () => Level.Of(0, Level.Few) }, { "Quiet", () => Level.Of(1, Level.Few) },
        { "Normal", () => Level.Of(1, Cores.Count) }, { "Fast", () => Level.Of(2, Cores.Count) }, { "Full", () => Level.Of(3, Cores.Count) }
    };

    Window window;
    FrameworkElement root;
    Slider jobs, threads;
    bool showing;   // the controls follow the file, not the user
    Level shown;
    readonly Graph[] graphs = { new Graph(), new Graph(), new Graph() };   // processor, memory, graphics card
    volatile int range = 600;   // seconds

    T Get<T>(string name) where T : class { return window.FindName(name) as T; }
    IEnumerable<RadioButton> Buttons(string group) { return Get<System.Windows.Controls.Panel>(group).Children.Cast<RadioButton>(); }

    Panel()
    {
        using (Stream xaml = typeof(Panel).Assembly.GetManifestResourceStream("Panel.xaml")) window = (Window)XamlReader.Load(xaml);
        root = Get<FrameworkElement>("Root");
        jobs = Get<Slider>("Jobs"); threads = Get<Slider>("Threads");
        jobs.Maximum = Level.MostJobs;
        threads.Minimum = Level.FewestCores; threads.Maximum = Cores.Count;
        Show(Level.Read(Heavy.State));
        jobs.ValueChanged += (s, e) => Choose((int)jobs.Value, (int)threads.Value);
        threads.ValueChanged += (s, e) => Choose((int)jobs.Value, (int)threads.Value);
        foreach (RadioButton b in Buttons("Presets"))
        {
            Func<Level> p = presets[(string)b.Content];
            b.Click += (s, e) => Choose(p());
        }
        foreach (RadioButton b in Buttons("Ranges")) { int seconds = int.Parse((string)b.Tag); b.Click += (s, e) => Over(seconds); }
        Get<ToggleButton>("Lock").Click += (s, e) =>
        {
            try { Outside.Locked = !Outside.Locked; }
            catch (IOException x) { Get<TextBlock>("Says").Text = "The lock was not changed: " + x.Message; }
            catch (UnauthorizedAccessException x) { Get<TextBlock>("Says").Text = "The lock was not changed: " + x.Message; }
            Get<ToggleButton>("Lock").IsChecked = Outside.Locked;
            Look();
        };
        Get<Border>("CpuPlot").Child = graphs[0]; Get<Border>("RamPlot").Child = graphs[1]; Get<Border>("GpuPlot").Child = graphs[2];
        var plots = Get<FrameworkElement>("Plots");
        plots.MouseMove += (s, e) => { hover = graphs[0].At(e.GetPosition(graphs[0]).X); Plot(); };
        plots.MouseLeave += (s, e) => { hover = -1; Plot(); };
        Over(range);
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (s, e) => Look();
        clock.Start();
    }

    void Over(int seconds)
    {
        range = seconds;
        foreach (RadioButton b in Buttons("Ranges")) b.IsChecked = (string)b.Tag == seconds.ToString();
        Get<TextBlock>("Left").Text = seconds == 3600 ? "1 h ago" : seconds == 60 ? "1 min ago" : seconds / 60 + " min ago";
        Get<TextBlock>("Middle").Text = seconds == 60 ? "30 s" : seconds / 120 + " min";
        Look();
    }

    void Choose(int j, int t) { Choose(Level.Of(j, t)); }

    void Choose(Level level)
    {
        if (showing) return;
        try { level.Write(Heavy.State); }
        catch (IOException e) { Get<TextBlock>("Says").Text = "The level was not saved: " + e.Message; return; }
        Show(level);
    }

    void Show(Level level)
    {
        showing = true;
        shown = level;
        jobs.Value = level.Jobs; threads.Value = level.Cores;
        foreach (RadioButton b in Buttons("Presets"))
        {
            string name = (string)b.Content;
            Level p = name == "Auto" ? null : presets[name]();
            b.IsChecked = p == null ? level.Auto : !level.Auto && p.Jobs == level.Jobs && p.Cores == level.Cores;
        }
        showing = false;
        Get<TextBlock>("JobsText").Text = level.Jobs.ToString();
        Get<TextBlock>("ThreadsText").Text = level.Cores.ToString();
        string on = level.Cores == Cores.Count ? "all " + Cores.Count + " threads" : level.Cores + " of " + Cores.Count + " threads";
        Get<TextBlock>("Says").Text = (level.Auto ? "Auto: " + level.Why + ". " : "") + (
            level.Jobs == 0 ? "Nothing new starts. What runs goes on, on " + on + "." :
            level.Jobs == 1 ? "One job at a time, on " + on + "." + (level.Cores <= Level.Few ? Spared(level.Cores) : "") :
            "Up to " + level.Jobs + " jobs of different projects at once, together on " + on + "." + (level.Auto ? "" : " The graphics card is shared too, so a game can stutter."));
    }

    static string Spared(int used)
    {
        return used <= Cores.Slow ? " Leaves the fast cores to a game." : used < Cores.Count ? " Leaves the other " + (Cores.Count - used) + " threads to a game." : "";
    }

    // ------------------------------------------------------------------ once a second

    class Seen { public List<Row> Running, Waiting; public double FreeGB; public double? GpuFree; public Curve Curve; public string Hinders, Besides; }

    int looking;

    void Look()
    {
        if (Interlocked.Exchange(ref looking, 1) == 1) return;
        bool small = window.WindowState == WindowState.Minimized;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Seen seen = null;
            try
            {
                History.Note(Heavy.State);   // also while the window is minimised
                if (!small) seen = See();
            }
            catch (IOException) { }   // a file changed under us; the next second sees it
            finally { looking = 0; }
            if (seen != null) window.Dispatcher.BeginInvoke((Action)(() => Draw(seen)));
        });
    }

    readonly Dictionary<int, TimeSpan> spent = new Dictionary<int, TimeSpan>();   // process: processor time at the last look
    DateTime last;

    Seen See()
    {
        DateTime now = DateTime.Now;
        double seconds = (now - last).TotalSeconds;
        last = now;
        var alive = new HashSet<int>();
        var running = Heavy.Running().Select(r =>
        {
            var pids = Job.PidsOf(r.Pid);
            double cpu = 0, gb = 0;
            foreach (int pid in pids)
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        TimeSpan total = p.TotalProcessorTime, before;
                        gb += p.WorkingSet64 / 1073741824.0;
                        if (spent.TryGetValue(pid, out before)) cpu += Math.Max(0, (total - before).TotalSeconds);
                        spent[pid] = total;
                        alive.Add(pid);
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            string detail = pids.Count == 0 ? "Its processes are not known, so the threads do not reach it"
                : string.Format(CultureInfo.InvariantCulture, "{0:0} % of the CPU, {1:0.0} GB of memory", 100 * cpu / Math.Max(0.2, seconds) / Cores.Count, gb);
            return new Row { Name = r.Name, Time = Span(now - r.Since), Detail = detail, Warning = Big(r.Reason), Measure = r.Measure };
        }).ToList();
        foreach (int gone in spent.Keys.Where(p => !alive.Contains(p)).ToList()) spent.Remove(gone);

        Outside.Look(Heavy.State);
        var besides = new[] { Outside.Cpu < 0 ? "" : "CPU " + Percent((float)Outside.Cpu), Outside.Card < 0 ? "" : "GPU " + Percent((float)Outside.Card) }.Where(x => x != "");
        long second = History.Now;
        return new Seen
        {
            Hinders = Outside.Hinders(Level.Read(Heavy.State)), Besides = string.Join(", ", besides),
            Running = running, FreeGB = Heavy.FreeGB(), GpuFree = Gpu.FreeGB(), Curve = Curve.Of(History.Read(Heavy.State, second), second, range),
            Waiting = Heavy.Waiting().Select(w => new Row { Name = w.Name, Time = Span(now - w.Since), Detail = Big(w.Reason), Measure = w.Measure }).ToList()
        };
    }

    static string Big(string s) { return s.Length > 0 ? char.ToUpper(s[0]) + s.Substring(1) : ""; }

    void Draw(Seen s)
    {
        // Read again: the user may have pressed something since.
        Level level = Level.Read(Heavy.State);
        if (!jobs.IsMouseCaptureWithin && !threads.IsMouseCaptureWithin && (level.Jobs != shown.Jobs || level.Cores != shown.Cores || level.Auto != shown.Auto || level.Why != shown.Why))
            Show(level);
        seen = s;
        Plot();
        Fill("Running", s.Running, s.Running.Count == 0 ? "Nothing runs" : "Running");
        int measurements = s.Waiting.Count(w => w.Measure);
        Fill("Waiting", s.Waiting, s.Waiting.Count == 0 ? "Nobody waits" : "Waiting: " + s.Waiting.Count + (measurements == 0 ? "" : ", measurements among them: " + measurements));
        // Where measurements stand now.
        bool measuring = s.Running.Any(r => r.Measure), locked = Outside.Locked;
        Get<ToggleButton>("Lock").IsChecked = locked;
        Get<System.Windows.Shapes.Ellipse>("CalmDot").Fill = (Brush)window.FindResource(measuring ? "Measure" : s.Hinders == null ? "Calm" : s.Hinders == Outside.Settling ? "Quiet" : "Accent");
        Get<TextBlock>("CalmText").Text = measuring ? "A measurement runs alone" + (locked ? ", the next ones are locked" : "") : locked ? "Measurements are locked"
            : s.Hinders == null ? "Calm: measurements go first" : "Measurements wait: " + s.Hinders;
        Get<TextBlock>("CalmDetail").Text = s.Besides == "" ? "" : "Besides the queue: " + s.Besides;
    }

    Seen seen;
    int hover = -1;   // the piece of the curves under the mouse

    void Plot()
    {
        if (seen == null) return;
        Curve c = seen.Curve;
        int at = hover < c.Cpu.Length ? hover : -1, now = c.Cpu.Length - 1;
        while (at < 0 && now > 0 && float.IsNaN(c.Cpu[now])) now--;   // this second may not be written yet
        int i = at < 0 ? now : at;
        graphs[0].Show(c.Cpu, c.Step, at); graphs[1].Show(c.Memory, c.Step, at); graphs[2].Show(c.Gpu, c.Step, at);
        Get<TextBlock>("When").Text = at < 0 ? "Load of the PC" : c.Time(at).ToString("HH:mm:ss") + (float.IsNaN(c.Cpu[at]) ? ", not recorded" : "");
        Get<TextBlock>("CpuText").Text = Percent(c.Cpu[i]);
        Get<TextBlock>("RamText").Text = Percent(c.Memory[i]) + (at < 0 ? string.Format(CultureInfo.InvariantCulture, ", {0:0} GB free", seen.FreeGB) : "");
        Get<TextBlock>("GpuText").Text = !Gpu.There ? "not measured, needs an NVIDIA card" : Percent(c.Gpu[i]) + (at < 0 && seen.GpuFree != null ? string.Format(CultureInfo.InvariantCulture, ", {0:0.0} GB of its memory free", seen.GpuFree) : "");
    }

    static string Percent(float x) { return x >= 0 ? x.ToString("0", CultureInfo.InvariantCulture) + " %" : ""; }

    void Fill(string name, List<Row> rows, string head)
    {
        Get<TextBlock>(name + "Head").Text = head;
        var list = Get<ItemsControl>(name);
        var old = list.ItemsSource as List<Row>;
        if (old == null || !old.SequenceEqual(rows)) list.ItemsSource = rows;
    }

    static string Span(TimeSpan t) { return t.TotalMinutes < 1 ? (int)t.TotalSeconds + " s" : t.TotalHours < 1 ? (int)t.TotalMinutes + " min" : (int)t.TotalHours + " h " + t.Minutes.ToString("00"); }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string kind, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr w, int how);

    // ------------------------------------------------------------------ start

    static string PlaceFile { get { return Path.Combine(Heavy.State, "panel.txt"); } }

    // Where the user left it, unless that screen is gone.
    void Place()
    {
        try
        {
            double[] at = File.ReadAllText(PlaceFile).Split(' ').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (!screens.Contains(new Rect(at[0], at[1], 200, 60))) return;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = at[0]; window.Top = at[1]; window.Width = at[2]; window.Height = at[3];
            Over((int)at[4]);
        }
        catch (Exception e) { if (!(e is IOException || e is FormatException || e is IndexOutOfRangeException || e is UnauthorizedAccessException)) throw; }
    }

    void Keep()
    {
        Rect r = window.RestoreBounds;
        if (r.IsEmpty) return;
        try { File.WriteAllText(PlaceFile, string.Join(" ", new[] { r.Left, r.Top, r.Width, r.Height, range }.Select(x => x.ToString("0", CultureInfo.InvariantCulture)))); }
        catch (IOException) { }
    }

    void Shot(string file, string[] press)
    {
        root.Measure(new Size(444, 900)); root.Arrange(new Rect(0, 0, 444, 900));
        foreach (RadioButton b in Buttons("Presets").Concat(Buttons("Ranges")))
            if (press.Contains((string)b.Content)) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if (press.Contains("Lock")) Get<ToggleButton>("Lock").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        foreach (string p in press.Where(p => p.StartsWith("at="))) hover = int.Parse(p.Substring(3));
        var end = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        end.Tick += (s, e) =>
        {
            root.UpdateLayout();
            var picture = new RenderTargetBitmap(888, 1800, 192, 192, PixelFormats.Pbgra32);
            picture.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(picture));
            using (var f = File.Create(file)) png.Save(f);
            Dispatcher.ExitAllFrames();
        };
        end.Start();
        Dispatcher.Run();
    }

    [STAThread]
    public static void Main(string[] args)
    {
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;   // nothing of the graphics card for the panel, it belongs to the game
        if (args.Length > 1 && args[0] == "--shot") { new Panel().Shot(args[1], args.Skip(2).ToArray()); return; }
        bool first;
        using (new Mutex(true, @"Local\heavy-load-panel", out first))
        {
            if (!first)
            {
                IntPtr there = FindWindow(null, "Load");
                if (there != IntPtr.Zero) { ShowWindow(there, 9); SetForegroundWindow(there); }   // 9: SW_RESTORE
                return;
            }
            var panel = new Panel();
            panel.Place();
            panel.window.Closing += (s, e) => panel.Keep();
            new Application().Run(panel.window);
        }
    }
}
