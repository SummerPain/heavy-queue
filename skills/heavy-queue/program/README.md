# heavy

One queue for the heavy jobs of this PC, whatever project or Claude session starts them: builds, renders, engine runs, video encodes, big
test suites, headless browsers. The user sets how many run at once and how much of the processor they get, while they run (the Load panel).

```
heavy run --name "Shop: page checks" --minutes 20 -- powershell -File tools/check.ps1 ...
heavy status            the level, what runs and whether it seems to hang, who waits and why, which other locks are held (--json for programs)
```

`heavy run` waits for its turn and for free memory, then runs the command hidden, at below-normal priority. It stops the job when it runs
past `--minutes` (40), uses more than `--max-mem` (16 GB), the PC has under 4 GB left, or the shell that started it is gone. Whatever the
job leaves running is ended with it. The exit code is the job's own; 75 gave up waiting (`--wait`, 120 min), 76 the shell is gone, 124 too
long, 137 memory. All options: `heavy` alone.

A job starts when `--min-free` GB of memory are free (6). These sizes are for a PC with about 32 GB or more. A smaller one gets its share:
starts at a fifth of its memory, stops a job at half, keeps an eighth for the rest.

A wait can be long: start it in the background. From Git Bash: `~/tools/heavy/heavy.exe`.

A PowerShell script that holds the turn itself:

```powershell
. "$env:USERPROFILE\tools\heavy\heavy.ps1"
Enter-Heavy 'Shop: page checks'     # -WaitMinutes 120, -MinFreeGB 6, -Key, -MinGpuGB 4, -Log, -WithShell: give up when the shell that started it ends
try { ... } finally { Exit-Heavy }
```

## The Load panel

`load.exe`. Six levels and two sliders; a change applies within a second, also to what runs.

| Level | Jobs at once | Threads for all of them |
| --- | --- | --- |
| Auto | Quiet, Normal or Full, by what the user does | |
| Pause | 0: nothing new starts, what runs goes on | a fifth, at least 2 |
| Quiet | 1 | a fifth, at least 2 |
| Normal | 1 | all |
| Fast | 2 | all |
| Full | 3 | all |

Few threads means the slow (efficiency) cores first, on a processor that has them, and then the last ones, so the fast ones stay free for a
game. On fewer threads the clock of `--minutes` runs slower, down to a quarter; time limits inside a project's own scripts do not know about
it. The graphics card has no such brake: only fewer jobs help there. A pause does not count as waiting.

The level is the user's (`state\level.txt`). Claude reads it with `heavy status` and never changes it unless the user says so in chat; then
it is `heavy level JOBS THREADS` or `heavy level auto`. Without the file it is Normal.

**Auto**, in this order: a game in front, or anything that fills the screen: Quiet. Nobody touched mouse or keyboard for 10 minutes: Full. A
game open behind other windows: Quiet. Otherwise Normal. `games.txt` says which programs are games, by their path; no handle to a game is
opened, because of anti-cheat drivers. It works with the panel closed: every waiter and holder looks for itself every 3 seconds.

**The curves** show processor, memory and graphics card over the last minute, 10 minutes, 30 minutes or hour, each point an average, green
up to 40 % and red from 95 %; the mouse shows time and values. They are read from `state\load.bin`, one sample a second in a ring of 3600,
70 KB that never grow. Whoever holds a turn writes it, and the panel while it is open, also minimised; when neither was there, the curve has
a gap.

**The graphics card** is asked through NVIDIA's driver. With a card of another maker, or none, its curve stays empty, the panel says so, and
nothing waits for graphics memory.

## Side by side

From two jobs up, a job starts beside others when all of this holds:

- **They are of different projects.** The project is the first word of the name, before the colon: "Shop v2: page checks" is Shop. A name
  without a colon runs beside nobody.
- **Or both say what they use**, with `--key A,B`, `-Key`, or the environment variable `HEAVY_KEY` (which reaches a script that knows
  nothing of it), and no key is in both. Name everything that two jobs of the project must not use at the same time: the checkout, a fixed
  port, an output folder. Leave the key out when unsure.
- Twice the usual memory is free (6 GB more than it asks for) and 4 GB of graphics memory (`--min-gpu`, 0 for a job that draws nothing),
  and the last job started a minute ago.

The order is still first come, first served. Only a job that may not run beside what runs now lets those behind it pass.

When memory runs out, the last job that `heavy run` started is stopped first.

A waiting job that has to be started again keeps its place with `HEAVY_ASKED` set to the time that `heavy status` shows for it
(`HEAVY_ASKED=2027-01-31T10:08:20`). For nothing else.

## Jobs that seem to hang

The holder of a turn looks at its job every 5 seconds. The panel (in yellow) and `heavy status` (behind `!`) then say:

| Mark | When |
| --- | --- |
| `silent for 7 min, no processor and no disk` | For 5 minutes all processes of the job together used under 5 % of one thread and moved under 100 KB a second. |
| `…; a message window is open: "title: text"` | The same, told after 1 minute: on the desktop that nobody sees, nobody can press its button. |
| `…; it seems to wait for the lock "name", which Film: render holds` | The same, and another job of the queue holds a lock (a mutex) that this one has open too. |
| `busy, but its log has not grown for 12 min` | Only with `--log` or `-Log`: the processor works, the log stands still for 10 minutes. |

A mark goes away once the job works again. **Nothing is stopped because of it**: a job that waits for another one, for an answer from the
network or for the graphics card alone can be silent and well. `heavy run` writes the mark into its own output too. Locks other than mutexes
are not seen, and a job that still waits for its turn is never marked.

## Focus and nesting

**A job cannot take the focus from what the user does.** Everything it starts runs on a Windows desktop of its own, `heavy`, that is never
shown: what `heavy run` starts, and what a script starts between `Enter-Heavy` and `Exit-Heavy`. A hidden window is not enough: some
programs, a batch-mode Unity for one, take the focus at every start all the same. So nothing in a job can show the user a window, capture
the screen or press keys in another program. A window the user has to see starts outside the queue.

A job that starts another script which also asks for a turn goes straight on: the turn is passed down in `HEAVY_TURN`.

**Never wrap a script that takes one of the locks in `locks.txt` itself**: during the turn the queue holds that lock, so the script inside
would wait for its own turn to end. Start it the way its project does.

## How it holds

- There are four places, `state\turn.txt`, `turn2.txt` and so on, each kept open by the process whose job runs; the level says how many of
  them are used. `state\queue\` has one file for each waiter (name, keys, why it waits), kept open too and deleted by Windows when its
  process ends. A killed session leaves nothing behind. Nobody is in charge: every waiter works out from these files whether it is next.
- Each job is in a Windows job object, `Local\heavy-<process>`. The holder of the turn changes its threads there when the level changes.
- `locks.txt` lists the locks of scripts that do not use the queue yet. The first place takes each of them, so those scripts and the queue
  wait for each other. While only other places are taken, such a script can start beside them; that happens from level Fast up. Two such
  scripts still do not see each other: that ends only when they move to the queue.
- A lock of another tool that is older than 6 hours and has no process behind it is passed by with a message, never deleted. A lock folder
  whose `owner.txt` begins with `runner=<process>`, and maybe `<program>=<process>` after it, is cleared once neither runs.
- `state\history.tsv`: start, name, seconds waited, seconds run, exit code (only for `heavy run`), most memory in GB.

## Limits

- 64-bit Windows 10 or 11. A processor with more than 64 threads gives the jobs its first 64.
- The programs are built on this PC and not signed. Smart App Control, where it is on, may refuse to run them.
- The queue knows only what is started through it or listed in `locks.txt`.

## Updating and changing it

The sources and the installer are in the skill `heavy-queue` (`~/.claude/skills/heavy-queue`, github.com/SummerPain/heavy-queue).
`install.ps1` there updates this folder while jobs run and keeps `games.txt`, `locks.txt`, `LOCAL.md` and `state`. What is particular to
this PC (which projects use the queue, which old locks are still needed) belongs into `LOCAL.md` beside this file: this one is overwritten.

After a change to the sources: `install.ps1 -To <scratch folder>`, then `python program\test_heavy.py <scratch folder>`: the checks work in
homes of their own, beside the real queue (about 20 s). `load.exe --shot FILE ["1 h"]` saves a picture of the panel without opening it; with
the name of a level it presses that too, so set `HEAVY_HOME` to a scratch folder then. Install last.

Waiters that started before an update keep the program they started with, so the files in `state` have to stay readable for it.
