---
name: heavy-queue
description: One queue for the heavy jobs of all Claude sessions on a Windows PC (builds, renders, engine runs, encodes, big test suites, headless browsers), with a Load panel where the user sets how much may run while they work or play. Use to set the queue or its panel up, update or change it; before starting heavy work on a PC that has it (`~/tools/heavy`); when a job waits, seems to hang, was stopped, or two should run side by side; when a project's own script or lock should move to the queue; and when the user says that sessions slow down, freeze or crowd their PC, or steal the focus.
---

# Heavy queue

Sessions do not know of each other. Three of them starting a build each can freeze the PC. Here every heavy job takes a **turn** in one
queue: `heavy.exe run` waits for it, runs the job hidden at below-normal priority, and ends whatever it leaves behind. The **level**, how
many jobs run at once and on how many threads, belongs to the user, who sets it in the Load panel.

How it works in full, all options and limits: [program/README.md](program/README.md), installed as `~/tools/heavy/README.md`. Windows 10
and 11 only; on another system say so and stop.

## Set up or update

1. **Look.** `powershell -NoProfile -ExecutionPolicy Bypass -File <this folder>/install.ps1 -Check` says what is installed. Read `LOCAL.md`
   in `~/tools/heavy` if there is one: it holds what is particular to this PC. An installed queue `without a version` was not made by this
   installer: compare it with `program/` first and ask the user before replacing it.
2. **Install.** The same command without `-Check`. It compiles on this PC with what Windows brings along, tries a job, and swaps the programs
   while jobs run. `games.txt`, `locks.txt`, `LOCAL.md` and `state` stay. Done when it says `Installed` and `heavy.exe status` answers.
3. **Panel.** Tell the user that `~/tools/heavy/load.exe` is the panel and offer to open it; it comes to the front, so open it on their yes.
   Offer the shortcut (`-ShortcutIn Desktop`). A panel that was open during an update has to be closed and opened again.
4. **Rules.** Without them only sessions that load this skill use the queue. Show the user the text of [rules.md](rules.md), fitted to what
   they run, and where it goes (`~/.claude/CLAUDE.md`). Write it only on their yes.
5. **Neighbours.** Search the user's projects for scripts that start heavy work or keep a lock of their own, and list them with what you would
   change ("Move a project's script"). Change them when the user agrees.

## Hand out work

**Heavy** is what loads many cores, much memory or the graphics card for more than about a minute. Everything else runs directly.

```
~/tools/heavy/heavy.exe run --name "<project: what>" --minutes 20 -- <command>
```

- The name starts with the project and a colon: jobs of different projects may run side by side, and the user reads it in the panel.
- Start it in the background and go on with other work; the wait can be an hour. You are told when it ends, so no polling.
- `--minutes` is twice what you expect. Raise `--max-mem` only for a job known to need it. `--log FILE` shows the end of its log when it is
  stopped, and lets the panel say when the log stands still.
- Many independent single-core runs are one job: a script that keeps up to 8 of them going, fewer on a small processor.
- A script that takes its turn itself (`Enter-Heavy`, `heavy.exe run` inside, or a lock in `locks.txt`) is started plainly.
- A job runs on a desktop that nobody sees. What the user has to see, or what captures the screen, starts outside the queue.
- A measurement of speed gets `--kind measure`: it runs alone and only on a calm PC, so its wait can be long. When its output says
  `disturbed`, run it again.

After it: 0 is success, the job's own code is its own error. 75 it never got its turn, 76 the shell that asked is gone, 124 it ran too long,
137 memory. For 124 and 137 read the log and find the cause before a second try with a higher limit.

## When something waits

`heavy.exe status` gives the reason for each waiter. What to do about it:

| Reason | What to do |
| --- | --- |
| `running: …`, `next: …` | Wait. It is first come, first served. |
| `paused in the Load panel` | The user's choice. Say so and wait. |
| `at the end of the queue: …` | A measurement: a game or program loads the PC, the level gives too few threads, or the user locked it. Say which and wait. |
| `not beside: …` | Same project, or a shared key. If the two really share nothing, give both keys (below). |
| `memory: …`, `graphics memory: …` | Close what you started yourself and no longer need. Lower `--min-free` or `--min-gpu` only for a job you know is small. |
| `another tool: …` | A script outside the queue holds its lock. Is it alive? Then wait, and move that script to the queue later. |
| `a Unity run outside the queue …` | Somebody started Unity directly. Yours: stop it and start it through the queue. |

Tell the user in one line what waits for what. When a higher level would help, say so: they press it. Set it yourself (`heavy.exe level JOBS
THREADS`, `heavy.exe level auto`) only when they asked for that in chat.

A waiter that must be started again, because its command was wrong or its session ended, keeps its place: set `HEAVY_ASKED` to the time
`status` shows for it, stop the old one, start the new one.

## When a job seems to hang

The panel and `status` mark a running job that does nothing: `(! silent for 7 min …)`. The mark is a hint. Find out before stopping anything:

1. `it seems to wait for the lock …`: it waits for the other job named there. Leave it.
2. `a message window is open: …`: nobody can answer it. Read the text, stop the job, remove the cause.
3. Plain `silent …` or `busy, but its log …`: read its log, and look at which step it is in and what that step waits for (network, a lock file,
   a program that has ended). Compare with how long the step usually takes.

Stop only a job this session started; of another session's job tell the user what you found.

## Two jobs of one project side by side

By default a project runs one job at a time. **Keys** allow more: each job names what it uses alone (`--key checkout-a,port-8080`, or
`HEAVY_KEY` in the environment), and two whose keys differ go together. A missing key costs a wait; a wrong one costs two broken runs. So
before giving keys, find what the two share:

- the project folder: most engines and build tools allow one process for each checkout. Give every job a worktree or copy of its own;
- fixed ports of dev servers, debuggers and test runners;
- output, cache and log folders with a fixed path, also in `%TEMP%` and `%APPDATA%`;
- the registry and settings of the program itself, licence servers, a database, a device;
- files that one job writes and the other reads.

Search the scripts for each of these, make what is shared separate or name it as a key, then run the two together once and compare their
results with single runs. Leave the keys out while anything on the list is unclear.

## Move a project's script

1. Find how it starts heavy work now, every caller of that, and any lock it takes.
2. In PowerShell: dot-source `heavy.ps1`, `Enter-Heavy '<project: what>'`, and `Exit-Heavy` in a `finally`. In anything else: start the heavy
   step through `heavy.exe run`. The turn covers the heavy step only, not the reading of its results.
3. Remove its own lock. While other checkouts still hold the old script, list that lock in `~/tools/heavy/locks.txt`, so that both wait for
   each other.
4. Run it once beside another job and look at `heavy.exe status`: it waits, gets its turn and gives it back. Note the project in `LOCAL.md`.

## Change the program

Change the sources in `program/`, then follow "Updating and changing it" in its README: build into a scratch folder, run the checks (they need
Python), look at a picture of the panel, install last. Try everything with `HEAVY_HOME` set to a scratch folder: the real one holds the
user's level and the live queue. Waiters keep the program they started with, so what is written in `state` must stay readable for them.
