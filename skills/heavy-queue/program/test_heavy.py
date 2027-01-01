"""Checks of heavy.exe, each in a home of its own, so the real queue and the real locks are never touched.
    python test_heavy.py            the installed programs, all checks side by side (about 20 s)
    python test_heavy.py FOLDER     those that "install.ps1 -To FOLDER" put there
    python test_heavy.py FOLDER measure game      only the checks with one of these words in their name
"""
import json, os, shutil, struct, subprocess, sys, tempfile, time, traceback
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else Path(os.environ["USERPROFILE"], "tools", "heavy")
EXE = str(HERE / "heavy.exe")
PY = sys.executable
HIDE = 0x08000000  # CREATE_NO_WINDOW


class Box:
    """A home for one check: its own queue, its own locks.txt."""

    def __init__(self, locks=""):
        self.dir = Path(tempfile.mkdtemp(prefix="heavy-test-"))
        (self.dir / "home").mkdir()
        (self.dir / "home/locks.txt").write_text(locks.replace("@", str(self.dir)), encoding="ascii")
        shutil.copy(EXE, self.dir / "home/heavy.exe")
        shutil.copy(HERE / "heavy.ps1", self.dir / "home/heavy.ps1")
        self.env = {**os.environ, "HEAVY_HOME": str(self.dir / "home"), "HEAVY_SETTLE": "0", "HEAVY_CALM": "1"}
        for name in ("HEAVY_TURN", "HEAVY_KEY", "HEAVY_KIND", "HEAVY_ASKED"):
            self.env.pop(name, None)
        self.log = self.dir / "log.txt"
        self.procs = []

    def level(self, *what):
        return subprocess.run([EXE, "level", *map(str, what)], env=self.env, capture_output=True, creationflags=HIDE).stdout.decode()

    def start(self, name, code, *opts, env={}):
        cmd = [EXE, "run", "--name", name, "--min-free", "0.1", "--min-gpu", "0", *opts, "--", PY, "-c", code, str(self.log)]
        p = subprocess.Popen(cmd, env={**self.env, **env}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
        self.procs.append(p)
        return p

    def status(self):
        return json.loads(subprocess.run([EXE, "status", "--json"], env=self.env, capture_output=True, creationflags=HIDE).stdout)

    def until(self, test, seconds=12):
        end = time.time() + seconds
        while time.time() < end:
            if test():
                return
            time.sleep(0.1)
        raise AssertionError("waited in vain; status " + json.dumps(self.status()))

    def close(self):
        for p in self.procs:
            if p.poll() is None:
                p.kill()
        time.sleep(0.3)
        shutil.rmtree(self.dir, ignore_errors=True)


def out(p, timeout=30):
    return p.communicate(timeout=timeout)[0].decode("utf-8", "replace")


def alive(pid):
    r = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, creationflags=HIDE).stdout
    return str(pid).encode() in r


# a job that writes when it began and ended
MARK = "import sys,time;f=open(sys.argv[1],'a');f.write('+%s\\n');f.flush();time.sleep(%s);f.write('-%s\\n')"


def mark(n, s=1):
    return MARK % (n, s, n)


def passes_output_arguments_and_exit_code(b):
    code = "import sys;print('hello');print(sys.argv[2:]);sys.exit(7)"
    p = subprocess.run([EXE, "run", "--name", "x -- y", "--min-free", "0.1", "--", PY, "-c", code, "log", "two words", 'a"b', "--name"],
                       env=b.env, capture_output=True, creationflags=HIDE)
    t = p.stdout.decode()
    assert p.returncode == 7, (p.returncode, t)
    assert "hello" in t and "['two words', 'a\"b', '--name']" in t, t


def one_at_a_time_in_the_order_of_asking(b):
    ps = []
    for n in "abcd":
        ps.append(b.start(n, mark(n, 0.5)))
        b.until(lambda: len(b.status()["waiting"]) + (b.status()["running"] is not None) >= 1)
        time.sleep(0.3)
    for p in ps:
        assert p.wait(30) == 0
    assert b.log.read_text().split() == ["+a", "-a", "+b", "-b", "+c", "-c", "+d", "-d"], b.log.read_text()
    assert len((b.dir / "home/state/history.tsv").read_text().splitlines()) == 4


def killed_owner_takes_its_job_along_and_frees_the_turn(b):
    a = b.start("a", "import os,sys,time;open(sys.argv[1],'w').write(str(os.getpid()));time.sleep(60)")
    b.until(lambda: b.log.exists() and b.log.read_text())
    child = int(b.log.read_text())
    c = b.start("c", "print('ran')")
    b.until(lambda: b.status()["waiting"])
    a.kill()
    assert "ran" in out(c)
    assert not alive(child), "the job outlived its owner"
    s = b.status()
    assert s["running"] is None and not s["waiting"], s


def killed_waiter_leaves_no_ticket(b):
    a = b.start("a", mark("a", 3))
    b.until(lambda: b.status()["running"])
    w = b.start("w", mark("w"))
    b.until(lambda: b.status()["waiting"])
    c = b.start("c", mark("c", 0.1))
    b.until(lambda: len(b.status()["waiting"]) == 2)
    w.kill()
    assert a.wait(20) == 0 and c.wait(20) == 0
    assert b.log.read_text().split() == ["+a", "-a", "+c", "-c"]


def dead_ticket_of_a_power_cut_is_cleared(b):
    q = b.dir / "home/state/queue"
    q.mkdir(parents=True)
    (q / "20200101-000000-000-1.txt").write_text("ghost")
    assert b.start("a", "print(1)").wait(15) == 0
    assert not list(q.iterdir())


def too_long(b):
    (b.dir / "job.txt").write_text("first\nlast words\n")
    code = "import subprocess,sys,time;p=subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)']);open(sys.argv[1],'w').write(str(p.pid));time.sleep(60)"
    p = b.start("a", code, "--minutes", "0.04", "--log", str(b.dir / "job.txt"))
    t = out(p)
    assert p.returncode == 124 and "last words" in t, (p.returncode, t)
    assert not alive(int(b.log.read_text())), "a grandchild is left"


def too_much_memory(b):
    p = b.start("a", "import time;x=bytearray(400<<20);x[::4096]=b'1'*len(x[::4096]);time.sleep(30)", "--max-mem", "0.25")
    t = out(p)
    assert p.returncode == 137 and "over its" in t, (p.returncode, t)


def below_normal_and_leftovers_end(b):
    code = ("import subprocess,sys,ctypes;print('class',hex(ctypes.windll.kernel32.GetPriorityClass(ctypes.c_void_p(-1))));"
            "p=subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)'],creationflags=0x20);open(sys.argv[1],'w').write(str(p.pid))")
    p = b.start("a", code)
    t = out(p)
    assert "class 0x4000" in t and "ended what the job left running: python" in t, t
    assert not alive(int(b.log.read_text()))


def nested_ask_goes_straight_on(b):
    inner = f"import subprocess,sys;r=subprocess.run([r'{EXE}','run','--name','in','--min-free','0.1','--',sys.executable,'-c','print(\\'inside\\')'],capture_output=True);print(r.stdout.decode(),r.returncode)"
    p = b.start("a", inner)
    t = out(p, 15)
    assert "inside" in t and p.returncode == 0, t


def gives_up_after_the_wait(b):
    b.start("a", mark("a", 20))
    b.until(lambda: b.status()["running"])
    p = b.start("w", mark("w"), "--wait", "0.03")
    t = out(p)
    assert p.returncode == 75 and "running: a" in t, (p.returncode, t)
    assert b.log.read_text().split() == ["+a"]


def ends_with_the_shell_that_started_it(b):
    sh = f"import subprocess,sys,time;subprocess.Popen([r'{EXE}','run','--name','a','--min-free','0.1','--',sys.executable,'-c','import os,sys,time;open(sys.argv[1],\\'w\\').write(str(os.getpid()));time.sleep(60)',sys.argv[1]]);time.sleep(60)"
    p = subprocess.Popen([PY, "-c", sh, str(b.log)], env=b.env, creationflags=HIDE)
    b.until(lambda: b.log.exists() and b.log.read_text())
    p.kill()
    b.until(lambda: b.status()["running"] is None)
    assert not alive(int(b.log.read_text()))


def powershell_holds_the_turn(b):
    ps = b.dir / "s.ps1"
    ps.write_text(f". '{b.dir}\\home\\heavy.ps1'\nEnter-Heavy 'ps: job' -MinFreeGB 0.1\ntry {{ '+ps' | Out-File -Append -Encoding ascii '{b.log}'; Start-Sleep 2; '-ps' | Out-File -Append -Encoding ascii '{b.log}' }} finally {{ Exit-Heavy }}\nStart-Sleep 30\n")
    p = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)], env=b.env, creationflags=HIDE)
    b.procs.append(p)
    b.until(lambda: (b.status()["running"] or {}).get("name") == "ps: job", 20)
    assert b.start("c", mark("c", 0.1)).wait(20) == 0       # while the PowerShell process still lives
    assert b.log.read_text().split() == ["+ps", "-ps", "+c", "-c"], b.log.read_text()


# writes the name of the desktop it runs on
WHERE = """import ctypes, sys
u = ctypes.windll.user32
u.GetThreadDesktop.restype = ctypes.c_void_p
n = ctypes.create_unicode_buffer(99)
u.GetUserObjectInformationW(ctypes.c_void_p(u.GetThreadDesktop(ctypes.windll.kernel32.GetCurrentThreadId())), 2, n, 198, None)
open(sys.argv[1], 'a').write(sys.argv[2] + ':' + n.value + '\\n')
"""


def a_job_runs_where_it_cannot_take_the_focus(b):
    (b.dir / "where.py").write_text(WHERE)
    code = f"import subprocess,sys;[subprocess.run([sys.executable,r'{b.dir / 'where.py'}',sys.argv[1],n],creationflags=f) for n,f in (('plain',0),('hidden',0x08000000))]"
    assert b.start("a", code).wait(20) == 0
    assert b.log.read_text().split() == ["plain:heavy", "hidden:heavy"], b.log.read_text()


def so_does_what_a_powershell_holder_starts(b):
    (b.dir / "where.py").write_text(WHERE)
    ps = b.dir / "s.ps1"
    ps.write_text(f"""
function Go($n) {{ Start-Process '{PY}' -ArgumentList '{b.dir / 'where.py'}', '{b.log}', "$n-shell" -WindowStyle Hidden -Wait; & '{PY}' '{b.dir / 'where.py'}' '{b.log}' "$n-direct" }}
. '{b.dir}\\home\\heavy.ps1'
foreach ($n in 1, 2) {{ Enter-Heavy 'ps' -MinFreeGB 0.1; Go "in$n"; Exit-Heavy; Go "out$n" }}
""")
    p = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)], env=b.env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
    b.procs.append(p)
    t = out(p)
    assert b.log.exists() and b.log.read_text().split() == [f"{io}{n}-{how}:{d}" for n in (1, 2) for io, d in (("in", "heavy"), ("out", "Default")) for how in ("shell", "direct")], (b.log.exists() and b.log.read_text(), t)


# ---------------------------------------------------------------- the user's level

THREADS = os.cpu_count()

# writes how many threads it may use into <name>.threads, whenever that changes, until the log's folder has a file "stop"
COUNT = """import ctypes, os, sys, time
k = ctypes.windll.kernel32
k.GetCurrentProcess.restype = ctypes.c_void_p
last = None
while not os.path.exists(os.path.join(os.path.dirname(sys.argv[1]), 'stop')):
    p, s = ctypes.c_uint64(), ctypes.c_uint64()
    k.GetProcessAffinityMask(ctypes.c_void_p(k.GetCurrentProcess()), ctypes.byref(p), ctypes.byref(s))
    if p.value != last:
        last = p.value
        with open(os.path.join(os.path.dirname(sys.argv[1]), sys.argv[2] + '.threads'), 'w') as f: f.write(str(bin(last).count('1')))
    time.sleep(0.05)
"""

# puts it into a job object of its own first, as some build scripts do it with what they start
NEST = """import ctypes, subprocess, sys
k = ctypes.windll.kernel32
k.CreateJobObjectW.restype = ctypes.c_void_p
p = subprocess.Popen([sys.executable, sys.argv[2], sys.argv[1], 'nested'], creationflags=4)
assert k.AssignProcessToJobObject(ctypes.c_void_p(k.CreateJobObjectW(None, None)), ctypes.c_void_p(int(p._handle)))
ctypes.windll.ntdll.NtResumeProcess(ctypes.c_void_p(int(p._handle)))
p.wait()
"""


def threads(b, *names):
    files = [b.dir / (n + ".threads") for n in names]
    return [f.read_text() if f.exists() else "" for f in files]


def names(b):
    s = b.status()
    return sorted(r["name"] for r in s["runs"]), [w["name"] for w in s["waiting"]]


def several_at_once_when_the_level_says_so(b):
    b.level(2)
    ps = []
    for n in ("a: 1", "b: 1", "c: 1"):
        ps.append(b.start(n, mark(n[0], 3)))
        time.sleep(0.4)
    b.until(lambda: names(b) == (["a: 1", "b: 1"], ["c: 1"]))
    time.sleep(1.2)
    assert names(b)[1] == ["c: 1"], "a third one started at level 2"
    b.level(3)
    b.until(lambda: names(b) == (["a: 1", "b: 1", "c: 1"], []), 3)
    assert [p.wait(20) for p in ps] == [0, 0, 0]
    assert b.log.read_text().split()[:3] == ["+a", "+b", "+c"], b.log.read_text()
    assert b.status()["running"] is None and not list((b.dir / "home/state/queue").iterdir())


def one_project_never_beside_itself_unless_the_keys_differ(b):
    b.level(4)
    ps = [b.start("p: 1", mark("p1", 4), "--key", "one")]
    b.until(lambda: names(b)[0])
    tag = lambda n: n.replace(" v2", "").replace(": ", "")
    for n, keys in (("p v2: 2", ()), ("p: 3", ("--key", "three")), ("P: 4", ("--key", "x,ONE")), ("q: 1", ()), ("noproject", ()), ("r: 1", ())):
        ps.append(b.start(n, mark(tag(n), 0.3), *keys))
        b.until(lambda: n in sum(names(b), []) or (b.log.exists() and "+" + tag(n) in b.log.read_text()))
    b.until(lambda: "-q1" in b.log.read_text(), 6)
    s = {w["name"]: w["why"] for w in b.status()["waiting"]}
    # p v2: 2 names no key, so it waits for all of p, and p: 3 behind it does not overtake it
    assert set(s) == {"p v2: 2", "p: 3", "P: 4", "noproject", "r: 1"} and "not beside: p: 1" in s["p v2: 2"] and "p v2: 2, which goes first" in s["p: 3"], s
    assert "-p1" not in b.log.read_text(), "too slow a check: nothing was compared"
    assert [p.wait(30) for p in ps] == [0] * 7
    log = b.log.read_text().split()
    assert log.index("-p1") < log.index("+p2") and log.index("-p2") < log.index("+p3"), log
    n = log.index("+noproject")
    assert log[n + 1] == "-noproject" and log.index("+r1") > n, log


def different_keys_of_one_project_go_together(b):
    b.level(2)
    a, c = b.start("p: 1", mark("a", 3), env={"HEAVY_KEY": "one"}), b.start("p: 2", mark("c", 3), "--key", "two")
    b.until(lambda: names(b) == (["p: 1", "p: 2"], []))
    assert a.wait(20) == 0 and c.wait(20) == 0


def the_level_reaches_jobs_that_run(b):
    (b.dir / "count.py").write_text(COUNT)
    (b.dir / "nest.py").write_text(NEST)
    code = (f"import subprocess,sys;a=[sys.executable,r'{b.dir / 'count.py'}',sys.argv[1]];"
            f"p=[subprocess.Popen(a+['plain']),subprocess.Popen([sys.executable,r'{b.dir / 'nest.py'}',sys.argv[1],r'{b.dir / 'count.py'}']),"
            f"subprocess.Popen([r'{EXE}','run','--name','in','--min-free','0.1','--']+a+['inner'],stdout=-3)];[x.wait() for x in p]")
    b.level(1, min(6, THREADS))
    p = b.start("a: 1", code)
    for n in [min(n, THREADS) for n in (6, 2, 10, THREADS, 4, THREADS)]:
        b.level(1, n)
        b.until(lambda: threads(b, "plain", "nested", "inner") == [str(n)] * 3, 6)
    (b.dir / "stop").write_text("")
    assert p.wait(20) == 0
    assert "of %d threads" % THREADS in b.level()


def a_powershell_holder_follows_the_level_too(b):
    (b.dir / "count.py").write_text(COUNT)
    ps = b.dir / "s.ps1"
    ps.write_text(f". '{b.dir}\\home\\heavy.ps1'\nEnter-Heavy 'ps: job' -MinFreeGB 0.1 -MinGpuGB 0 -Key one\n& '{PY}' '{b.dir / 'count.py'}' '{b.log}' in\nExit-Heavy\nStart-Sleep 1\nRemove-Item '{b.dir / 'stop'}'\n& '{PY}' '{b.dir / 'count.py'}' '{b.log}' out\n")
    b.level(1, 4)
    p = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)], env=b.env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
    b.procs.append(p)
    b.until(lambda: threads(b, "in") == ["4"], 20)
    assert b.status()["runs"][0]["keys"] == "one"
    b.level(1, 2)
    b.until(lambda: threads(b, "in") == ["2"], 4)
    (b.dir / "stop").write_text("")
    b.until(lambda: threads(b, "out") == [str(THREADS)], 6)    # after its turn it is free again, although the level still says 2
    (b.dir / "stop").write_text("")
    assert not out(p).strip()
    peak = (b.dir / "home/state/history.tsv").read_text().split("\t")[-1]
    assert float(peak) > 0, "no memory was noted for a script that holds the turn itself"


def a_pause_starts_nothing_and_counts_for_nobody(b):
    b.level(0)
    p = b.start("a: 1", mark("a", 0.1), "--wait", "0.05")
    b.until(lambda: any("paused" in w["why"] for w in b.status()["waiting"]))
    time.sleep(4)
    assert p.poll() is None and not b.log.exists()
    b.level(1)
    assert p.wait(10) == 0


def fewer_threads_give_a_job_more_time(b):
    b.level(1, 2)
    p = b.start("a: 1", "import time;time.sleep(5)", "--minutes", "0.05")    # 3 s at full level, 12 s at a quarter or less
    assert p.wait(20) == 0


def a_restarted_waiter_keeps_its_place(b):
    a = b.start("a: 1", mark("a", 3))
    b.until(lambda: b.status()["running"])
    first = b.start("b: 1", mark("b", 0.1))
    b.until(lambda: len(names(b)[1]) == 1)
    since = b.status()["waiting"][0]["since"]
    time.sleep(1.1)
    c = b.start("c: 1", mark("c", 0.1))
    b.until(lambda: len(names(b)[1]) == 2)
    first.kill()
    again = b.start("b: 1", mark("b", 0.1), env={"HEAVY_ASKED": since})
    b.until(lambda: names(b)[1] == ["b: 1", "c: 1"])
    assert [p.wait(20) for p in (a, again, c)] == [0, 0, 0]
    assert b.log.read_text().split() == ["+a", "-a", "+b", "-b", "+c", "-c"]


def auto_follows_what_the_user_does(b):
    does = lambda what: (b.dir / "home/state/pretend.txt").write_text(what)
    (b.dir / "home/state").mkdir()
    few = max(2, THREADS // 5)
    seen = {}
    for what in ("front Chess", "away 9", "away 12", "open Chess", "here"):     # each level call is a new program: nothing is remembered
        does(what)
        b.level("auto")
        s = b.status()
        seen[what] = (s["jobs"], s["cores"], s["auto"])
    assert seen == {"front Chess": (1, few, "Chess is in front"), "away 9": (1, THREADS, "no game is open"), "away 12": (3, THREADS, "nobody at the PC for 12 min"),
                    "open Chess": (1, few, "Chess is open"), "here": (1, THREADS, "no game is open")}, seen
    # and programs that run already follow it: a second job starts when the user leaves, both get few threads when a game starts
    (b.dir / "count.py").write_text(COUNT)
    code = f"import subprocess,sys;subprocess.run([sys.executable,r'{b.dir / 'count.py'}',sys.argv[1],'a'])"
    ps = [b.start("a: 1", code), b.start("b: 1", code.replace("'a'", "'b'"))]
    b.until(lambda: len(names(b)[0]) == 1 and len(names(b)[1]) == 1)
    does("away 12")
    b.until(lambda: len(names(b)[0]) == 2, 7)
    does("front Chess")
    b.until(lambda: threads(b, "a", "b") == [str(few)] * 2, 7)
    (b.dir / "stop").write_text("")
    assert [p.wait(10) for p in ps] == [0, 0]
    b.level(2)
    assert b.status()["auto"] == "", "a level chosen by hand did not end Auto"


def the_load_is_noted_once_a_second_whoever_does_it(b):
    b.level(3)
    ps = [b.start(f"{n}: 1", "import time;time.sleep(6)") for n in "abc"]
    assert [p.wait(20) for p in ps] == [0, 0, 0]
    data = (b.dir / "home/state/load.bin").read_bytes()
    assert len(data) == 3600 * 20, len(data)
    samples = sorted(s for s in struct.iter_unpack("<qfff", data) if s[0])
    seconds = [s[0] for s in samples]
    assert 5 <= len(samples) <= 10 and len(set(seconds)) == len(seconds) and max(b - a for a, b in zip(seconds, seconds[1:])) <= 2, seconds
    assert all(s[0] % 3600 == data.index(struct.pack("<q", s[0])) // 20 for s in samples)
    assert all(0 <= s[1] <= 100 and 0 < s[2] < 100 and -1 <= s[3] <= 100 for s in samples), samples


# ---------------------------------------------------------------- jobs that seem to hang; 5 s stand for the 5 minutes

SILENT = {"HEAVY_SILENT": "5"}
BUSY = "e=time.time()+%s\nwhile time.time()<e: sum(range(9999))\n"


def why(b, name):
    return next((r["why"] for r in b.status()["runs"] if r["name"] == name), "")


def a_silent_job_is_marked_until_it_works_again(b):
    p = b.start("a: 1", "import time\ntime.sleep(8)\n" + BUSY % 4, env=SILENT)
    b.until(lambda: names(b)[0])
    time.sleep(2.5)
    assert why(b, "a: 1") == "", "marked too early"
    b.until(lambda: why(b, "a: 1").startswith("silent for "), 6)
    b.until(lambda: why(b, "a: 1") == "" and names(b)[0], 6)
    t = out(p)
    assert p.returncode == 0 and "the job is silent for" in t and "the job works again" in t, t


def a_silent_powershell_holder_is_marked_too(b):
    ps = b.dir / "s.ps1"
    ps.write_text(f". '{b.dir}\\home\\heavy.ps1'\nEnter-Heavy 'ps: job' -MinFreeGB 0.1 -MinGpuGB 0\n& '{PY}' -c 'import time;time.sleep(9)'\nExit-Heavy\n")
    p = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)], env={**b.env, **SILENT}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
    b.procs.append(p)
    b.until(lambda: why(b, "ps: job").startswith("silent for "), 20)
    assert not out(p).strip(), "it wrote into the script's output"


def an_open_message_window_is_told(b):
    b.start("a: 1", "import ctypes;ctypes.windll.user32.MessageBoxW(None, 'No licence | found', 'Render', 0)", env=SILENT)
    b.until(lambda: 'a message window is open: "Render: No licence / found"' in why(b, "a: 1"), 5)     # sooner than plain silence


def a_silent_job_tells_who_it_waits_for(b):
    b.level(3)
    lock = "import ctypes,time\nk=ctypes.windll.kernel32\nk.CreateMutexW.restype=ctypes.c_void_p\nm=ctypes.c_void_p(k.CreateMutexW(None,False,'heavy-check-%d'))\nk.WaitForSingleObject(m,-1)\n" % os.getpid()
    a = b.start("a: holds it", lock + BUSY % 14, env=SILENT)
    b.until(lambda: names(b)[0])
    time.sleep(1)
    c = b.start("c: wants it", lock, env=SILENT)
    ps = b.dir / "s.ps1"
    ps.write_text("$m = New-Object Threading.Mutex $false, 'heavy-check-%d'\ntry { $null = $m.WaitOne() } catch [Threading.AbandonedMutexException] { }\n" % os.getpid())
    cmd = [EXE, "run", "--name", "d: too", "--min-free", "0.1", "--min-gpu", "0", "--", "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)]
    d = subprocess.Popen(cmd, env={**b.env, **SILENT}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
    b.procs.append(d)
    said = lambda n: 'it seems to wait for the lock "heavy-check-%d", which a: holds it holds' % os.getpid() in why(b, n)
    b.until(lambda: said("c: wants it") and said("d: too"), 11)
    assert why(b, "a: holds it") == ""
    assert [p.wait(20) for p in (a, c, d)] == [0, 0, 0]


def a_busy_job_is_marked_only_when_its_log_stands_still(b):
    b.level(2)
    grows = "import sys,time\nf=open(sys.argv[1]+'.a','a')\ne=time.time()+14\nwhile time.time()<e: sum(range(99999));f.write('x');f.flush()\n"
    a = b.start("a: 1", grows, "--log", str(b.log) + ".a", env=SILENT)
    (b.dir / "still.txt").write_text("started")
    c = b.start("c: 1", "import time\n" + BUSY % 14, "--log", str(b.dir / "still.txt"), env=SILENT)
    b.until(lambda: why(b, "c: 1").startswith("busy, but its log has not grown for "), 14)
    assert why(b, "a: 1") == ""
    assert a.wait(20) == 0 and c.wait(20) == 0


# ---------------------------------------------------------------- measurements; 1 s stands for the half minute of calm

MEASURE = ("--kind", "measure")


def user(b, what):
    """What the programs are told about the PC: "here" is a calm one."""
    f = b.dir / "home/state/pretend.txt"
    f.parent.mkdir(exist_ok=True)
    for _ in range(100):
        try:
            return f.write_text(what)
        except PermissionError:    # read this moment
            time.sleep(0.02)
    raise AssertionError("pretend.txt could not be written")


def waits(b, name):
    return next((w["why"] for w in b.status()["waiting"] if w["name"] == name), "")


def a_measurement_goes_first_and_alone_on_a_calm_pc(b):
    user(b, "here")
    b.level(4)
    ps = [b.start("a: 1", mark("a1", 6))]
    b.until(lambda: names(b)[0] == ["a: 1"])
    ps.append(b.start("a: 2", mark("a2", 0.3)))
    b.until(lambda: names(b)[1] == ["a: 2"])
    ps.append(b.start("m: 1", mark("m", 2), *MEASURE))
    b.until(lambda: names(b)[1] == ["m: 1", "a: 2"])
    assert "first in the queue, starts when nothing else runs: a: 1" in waits(b, "m: 1"), waits(b, "m: 1")
    ps.append(b.start("c: 1", mark("c", 0.3)))    # could go beside a: 1, but not past the measurement
    b.until(lambda: "m: 1 (measurement), which goes first" in waits(b, "c: 1"))
    b.until(lambda: names(b)[0] == ["m: 1"])
    time.sleep(1.2)
    assert names(b) == (["m: 1"], ["a: 2", "c: 1"]), names(b)
    assert [p.wait(20) for p in ps] == [0] * 4
    assert b.log.read_text().split()[:4] == ["+a1", "-a1", "+m", "-m"], b.log.read_text()


def while_a_game_is_open_a_measurement_waits_behind_all(b):
    user(b, "open Chess")
    b.level(1)
    m = b.start("m: 1", mark("m", 0.2), *MEASURE, "--wait", "0.1")    # 6 s, which do not count while the game is open
    b.until(lambda: waits(b, "m: 1") == "at the end of the queue: Chess is open")
    a, c = b.start("a: 1", mark("a", 3)), b.start("c: 1", mark("c", 3))
    b.until(lambda: len(names(b)[1]) == 2)
    assert names(b)[1][1] == "m: 1", names(b)
    assert a.wait(20) == 0 and c.wait(20) == 0
    time.sleep(2)
    assert m.poll() is None and "+m" not in b.log.read_text(), "it ran beside a game, or gave up"
    user(b, "here")
    assert m.wait(10) == 0
    assert b.log.read_text().split()[4:] == ["+m", "-m"], b.log.read_text()


def other_load_puts_a_measurement_back(b):
    user(b, "here")
    b.level(2)
    a = b.start("a: 1", mark("a", 9))
    b.until(lambda: names(b)[0])
    m = b.start("m: 1", mark("m", 0.2), *MEASURE)
    b.until(lambda: "first in the queue" in waits(b, "m: 1"))
    c = b.start("c: 1", mark("c", 0.2))
    time.sleep(2)
    assert "+c" not in b.log.read_text()
    user(b, "busy film")
    assert c.wait(8) == 0 and a.poll() is None, "the job behind it did not pass"
    assert waits(b, "m: 1") == "at the end of the queue: film loads the processor", waits(b, "m: 1")
    user(b, "here")
    assert m.wait(20) == 0 and a.wait(1) == 0
    assert b.log.read_text().split() == ["+a", "+c", "-c", "-a", "+m", "-m"], b.log.read_text()


def a_disturbed_measurement_says_so(b):
    user(b, "here")
    m = b.start("m: 1", mark("m", 5), *MEASURE)
    b.until(lambda: names(b)[0])
    time.sleep(1)
    assert why(b, "m: 1") == "", why(b, "m: 1")
    user(b, "front Chess")
    b.until(lambda: why(b, "m: 1").startswith("disturbed at ") and "(Chess is in front)" in why(b, "m: 1"), 4)
    user(b, "here")
    t = out(m)
    assert m.returncode == 0 and "disturbed at" in t and "take its numbers with care" in t, t


def the_users_lock_holds_measurements_back_and_nothing_else(b):
    user(b, "here")
    lock = b.dir / "home/state/measure-lock.txt"
    press = lambda: subprocess.run([str(HERE / "load.exe"), "--shot", str(b.dir / "panel.png"), "Lock"], env=b.env, creationflags=HIDE, timeout=30)
    press()
    assert lock.exists() and b.status()["locked"]
    b.level(1)    # the level does not touch it
    m = b.start("m: 1", mark("m", 0.2), *MEASURE, "--wait", "0.1")    # 6 s, which do not count while it is locked
    b.until(lambda: waits(b, "m: 1") == "at the end of the queue: locked in the Load panel")
    a, c = b.start("a: 1", mark("a", 3)), b.start("c: 1", mark("c", 3))
    assert a.wait(20) == 0 and c.wait(20) == 0
    assert m.poll() is None and "+m" not in b.log.read_text()
    press()
    assert not lock.exists() and not b.status()["locked"]
    assert m.wait(10) == 0


def a_measurement_waits_for_all_threads(b):
    user(b, "here")
    b.level(1, 2)
    m = b.start("m: 1", mark("m", 0.2), *MEASURE)
    b.until(lambda: "the level gives only 2 of %d threads" % THREADS in waits(b, "m: 1"))
    b.level(1, THREADS)
    assert m.wait(10) == 0


def a_measurement_is_named_in_four_ways(b):
    user(b, "here")
    kind = lambda: (b.status()["running"] or {}).get("kind")
    for how in ({}, {"HEAVY_KIND": "measure"}):
        p = b.start("m: 1", mark("m", 1.5), *(() if how else MEASURE), env=how)
        b.until(kind)
        assert kind() == "measure" and p.wait(10) == 0
    ps = b.dir / "s.ps1"
    ps.write_text(f". '{b.dir}\\home\\heavy.ps1'\nEnter-Heavy 'ps: job' -MinFreeGB 0.1 -MinGpuGB 0 -Kind measure\nStart-Sleep 2\nExit-Heavy\n")
    p = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ps)], env=b.env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=HIDE)
    b.procs.append(p)
    b.until(kind, 20)
    assert kind() == "measure", kind()
    out(p)
    p = b.start("m: 1", mark("m", 0.1), "--kind", "quick")
    assert "measure or ordinary, not quick" in out(p) and p.returncode == 64
    # inside an ordinary turn it cannot be alone
    inner = f"import subprocess,sys;print(subprocess.run([r'{EXE}','run','--name','in','--kind','measure','--',sys.executable,'-c','1'],capture_output=True).stdout.decode())"
    assert "inside the turn of an ordinary job" in out(b.start("a: 1", inner))


def real_load_of_the_pc_is_seen_by_a_measurement(b):
    for _ in range(max(3, THREADS // 5) + 1):
        b.procs.append(subprocess.Popen([PY, "-c", "import time\n" + BUSY % 14], creationflags=HIDE | 0x4000))    # below normal
    b.start("m: 1", mark("m", 0.1), *MEASURE, env={"HEAVY_CALM": "4"})
    b.until(lambda: any(s in waits(b, "m: 1") for s in ("loads the processor", "loads the graphics card", "is open", "is in front")), 9)
    assert not b.log.exists()


LOCKS = "folder @\\lab.lock\nfile @\\hot.lock\nnew @\\HEAVY.lock\n"


def the_first_place_alone_holds_the_other_tools_locks(b):
    b.level(2)
    a = b.start("a: 1", mark("a", 2))
    b.until(lambda: names(b)[0])
    c = b.start("c: 1", mark("c", 6))
    b.until(lambda: len(names(b)[0]) == 2)
    assert a.wait(10) == 0
    b.until(lambda: not (b.dir / "lab.lock").exists(), 3)
    d = b.start("d: 1", mark("d", 0.2))
    b.until(lambda: (b.dir / "lab.lock").exists() or "+d" in b.log.read_text())
    assert d.wait(10) == 0 and c.wait(10) == 0
    assert b.log.read_text().split() == ["+a", "+c", "-a", "+d", "-d", "-c"], b.log.read_text()


def holds_the_other_tools_locks(b):
    p = b.start("a", mark("a", 3))
    b.until(lambda: b.status()["running"])
    for bad in (lambda: (b.dir / "lab.lock").mkdir(), lambda: open(b.dir / "HEAVY.lock", "x"), lambda: open(b.dir / "hot.lock", "r+")):
        try:
            bad()
        except OSError:
            continue
        raise AssertionError("another tool could take its lock during the turn")
    assert "heavy | a" in (b.dir / "hot.lock").read_text()
    assert p.wait(20) == 0
    assert not (b.dir / "lab.lock").exists() and not (b.dir / "HEAVY.lock").exists()
    open(b.dir / "hot.lock", "r+").close()


def killed_owner_leaves_no_other_lock(b):
    p = b.start("a", mark("a", 60))
    b.until(lambda: b.status()["running"])
    assert (b.dir / "lab.lock").exists() and (b.dir / "HEAVY.lock").exists()
    p.kill()
    b.until(lambda: not (b.dir / "lab.lock").exists() and not (b.dir / "HEAVY.lock").exists(), 5)


def waits_for_the_other_tools(b):
    lab = b.dir / "lab.lock"
    lab.mkdir()
    (lab / "owner.txt").write_text(f"runner={os.getpid()} unity=0 other tests")
    p = b.start("a", mark("a", 0.1))
    b.until(lambda: any("other tests" in o["owner"] and o["state"] == "held" for o in b.status()["others"]))
    time.sleep(1.5)
    assert not b.log.exists() and lab.exists(), "ran beside a live run of another tool"
    shutil.rmtree(lab)
    (b.dir / "HEAVY.lock").write_text("bench | from 10:00")
    time.sleep(2.5)
    assert not b.log.exists()
    (b.dir / "HEAVY.lock").unlink()
    assert p.wait(20) == 0


def clears_dead_and_passes_forgotten_locks(b):
    lab = b.dir / "lab.lock"
    lab.mkdir()
    (lab / "owner.txt").write_text("runner=999999 unity=999998 dead run")
    old = b.dir / "HEAVY.lock"
    old.write_text("bench | from 19:26")
    os.utime(old, (time.time() - 7 * 3600,) * 2)
    p = b.start("a", mark("a", 0.1))
    t = out(p)
    assert p.returncode == 0 and "ignoring a forgotten lock" in t, t
    assert not lab.exists() and old.exists(), "a dead run's folder stays, or somebody's file was deleted"


CHECKS = [(f, "") for f in (passes_output_arguments_and_exit_code, one_at_a_time_in_the_order_of_asking, killed_owner_takes_its_job_along_and_frees_the_turn,
          killed_waiter_leaves_no_ticket, dead_ticket_of_a_power_cut_is_cleared, too_long, too_much_memory, below_normal_and_leftovers_end,
          nested_ask_goes_straight_on, gives_up_after_the_wait, ends_with_the_shell_that_started_it, powershell_holds_the_turn,
          a_job_runs_where_it_cannot_take_the_focus, so_does_what_a_powershell_holder_starts, several_at_once_when_the_level_says_so,
          one_project_never_beside_itself_unless_the_keys_differ, different_keys_of_one_project_go_together, the_level_reaches_jobs_that_run,
          a_powershell_holder_follows_the_level_too, a_pause_starts_nothing_and_counts_for_nobody, fewer_threads_give_a_job_more_time,
          a_restarted_waiter_keeps_its_place, auto_follows_what_the_user_does, the_load_is_noted_once_a_second_whoever_does_it,
          a_silent_job_is_marked_until_it_works_again, a_silent_powershell_holder_is_marked_too, an_open_message_window_is_told,
          a_silent_job_tells_who_it_waits_for, a_busy_job_is_marked_only_when_its_log_stands_still,
          a_measurement_goes_first_and_alone_on_a_calm_pc, while_a_game_is_open_a_measurement_waits_behind_all, other_load_puts_a_measurement_back,
          a_disturbed_measurement_says_so, the_users_lock_holds_measurements_back_and_nothing_else, a_measurement_waits_for_all_threads, a_measurement_is_named_in_four_ways, real_load_of_the_pc_is_seen_by_a_measurement)]
CHECKS += [(f, LOCKS) for f in (the_first_place_alone_holds_the_other_tools_locks, holds_the_other_tools_locks, killed_owner_leaves_no_other_lock, waits_for_the_other_tools, clears_dead_and_passes_forgotten_locks)]
CHECKS = [c for c in CHECKS if not sys.argv[2:] or any(word in c[0].__name__ for word in sys.argv[2:])]


def one(check):
    f, locks = check
    b, t = Box(locks), time.time()
    try:
        f(b)
        return True, f"ok    {f.__name__} ({time.time() - t:.0f} s)"
    except Exception:
        return False, f"FAIL  {f.__name__}\n{traceback.format_exc()}"
    finally:
        b.close()


if __name__ == "__main__":
    with ThreadPoolExecutor(max(6, THREADS * 2 // 3)) as pool:    # they mostly wait
        results = list(pool.map(one, CHECKS))
    for ok, line in results:
        print(line)
    bad = sum(not ok for ok, _ in results)
    print(f"{len(results) - bad} of {len(results)} passed")
    sys.exit(bool(bad))
