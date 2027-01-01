# Heavy queue for Claude Code

A [Claude Code](https://claude.com/claude-code) skill for Windows PCs where several Claude sessions work at once. Sessions do not know of each other: three of them starting a build, a render and a test suite can freeze the PC, and a hidden program can still take the focus from what you are doing. With this skill every heavy job, whatever project or session starts it, waits for its turn in one queue, and you say how much may run.

<img src="docs/panel.png" width="420" alt="The Load panel: six levels, two sliders, curves of processor, memory and graphics card, where measurements stand and their lock, and the lists of running and waiting jobs">

*The Load panel, with an invented load.*

## What you get

- **A queue.** `heavy run --name "Shop: build" -- <command>` waits for its turn and for free memory, runs the command hidden at below-normal priority, stops it when it runs too long or takes too much memory, and ends whatever it leaves behind. A killed session leaves nothing blocked.
- **The Load panel.** Auto, Pause, Quiet, Normal, Fast and Full, and two sliders: how many jobs at once, on how many processor threads. A change reaches jobs that already run within a second. Curves show the load of the last minute to hour, and every waiting job says why it waits.
- **A mark on jobs that seem to hang.** Silent for minutes, stuck on a message window that nobody can see, waiting for another job's lock, or busy while the log stands still. It only tells; nothing is stopped because of it.
- **Measurements that mean something.** A job started with `--kind measure` runs alone, whatever the level says, and only on a calm PC: it waits at the end of the queue while a game is open or other programs load the processor or the graphics card, and goes to the front once they stop. The panel shows which it is, and has a lock for when you want no measurements at all.
- **Auto.** Quiet while a game is open or something fills the screen, Full after ten minutes without you, otherwise Normal.
- **No stolen focus.** Jobs run on a Windows desktop that is never shown.
- **Side by side where it is safe.** Jobs of different projects may run together. Two of one project do so only when they name what they use and nothing is in both.
- **A Claude that knows the rules.** The skill sets all this up, hands out heavy work through it, explains waits, and moves your projects' own scripts and locks over to it. The level stays yours: Claude changes it only when you say so.

## Needs

64-bit Windows 10 or 11. Nothing to download: the programs are built on your PC, from the sources here, with the compiler that is part of Windows. They are not signed, so Smart App Control may refuse to run them where it is on. The curve of the graphics card, and waiting for graphics memory, need an NVIDIA card; everything else works without one.

## Install

As a plugin, inside Claude Code:

```
/plugin marketplace add SummerPain/heavy-queue
/plugin install heavy-queue@heavy-queue
```

Or by hand: copy `skills/heavy-queue` into `~/.claude/skills/`.

Then tell Claude: "set up the heavy queue". It installs the programs into `%USERPROFILE%\tools\heavy`, offers a shortcut to the panel, and shows you a few rules for your `CLAUDE.md`, so that all your sessions use the queue. To set it up without Claude, or to update it, also while jobs run:

```
powershell -NoProfile -ExecutionPolicy Bypass -File skills\heavy-queue\install.ps1 -ShortcutIn Desktop
```

To remove it: take the rules out of `CLAUDE.md`, close the panel, and delete `%USERPROFILE%\tools\heavy` and the shortcut. Nothing is written anywhere else.

## More

[How the queue works, all options, levels and limits](skills/heavy-queue/program/README.md). The checks (`skills/heavy-queue/program/test_heavy.py`, Python 3, no packages) run beside a live queue without touching it.

## License

MIT
