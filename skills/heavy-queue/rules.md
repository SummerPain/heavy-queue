# Rules for the user's CLAUDE.md

The text between the lines goes into `~/.claude/CLAUDE.md` once the user has said yes to it. Every session reads it there, also those that
never load this skill. Fit the examples to what this user runs, and drop a rule that CLAUDE.md already has in other words.

---

## Heavy jobs on this PC

- Heavy work goes through one queue for all sessions and subagents: builds, engine runs (Unity, Unreal, Godot), renders, video and audio
  batches, large test suites, headless browsers, anything that loads many cores, much memory or the graphics card for more than about a
  minute. Start it with `~/tools/heavy/heavy.exe run --name "<project: what>" -- <command>`, in the background, because the wait can be
  long. Options, side by side, keys: `~/tools/heavy/README.md`.
- A project script that takes its turn itself is started plainly, never wrapped.
- I set in the Load panel how many jobs run at once and on how many threads. Read the level with `heavy.exe status`; change it only when I
  say so in chat.
- A batch of independent single-core runs is one job: up to 8 of them at a time, fewer on a PC with fewer cores.
- When a job is past its expected time, or `heavy.exe status` marks it as silent, read its log and find out what it waits for; stop it when it
  hangs. After it, see that its processes are gone.
- Performance measurements go in with `--kind measure`: the queue runs them alone and only on a calm PC, so they need no word from me. The
  lock for them in the Load panel is mine, like the level. Repeat a measurement whose output says `disturbed`.

---
