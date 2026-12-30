---
title: "pks brain sessions"
description: "Show this machine's coding sessions on your private Tråde page — what they are about, which are open right now — and optionally send messages from the page to an open session."
tags: [how-to, brain, sessions, traade]
category: infrastructure
status: stable
author: Poul Kjeldager
component: pks
usage: "pks brain sessions <command> [options]"
examples:
  - command: "pks brain sessions --dry-run"
    description: "Print what would be uploaded, field by field, and upload nothing"
  - command: "pks brain sessions install"
    description: "Keep watch running as a user service"
  - command: "pks brain sessions watch"
    description: "Run it in the foreground instead"
  - command: "pks brain sessions inbox connect --machine laptop-3f9a --cwd ."
    description: "Let the page send messages to sessions in this folder"
---

`pks brain sessions` keeps your Tråde page current with the sessions on this machine. What is uploaded to the page is metadata: title, short summary, tags, project and its folder, times, open or closed. Prompts, replies and tool output are not uploaded. `--dry-run` prints exactly what would be.

Titles and summaries are written by a model, which reads prompt text with secrets masked. With `--max-model-calls 0` no text is sent to a model, and sessions get plain titles.

One program does the work: `pks brain sessions watch`. It sends the overview, keeps open and closed sessions live, and receives messages from the page if you have turned that on.

## 1. Connect the machine

On your Tråde page, choose **Tilslut maskine** and run the line it shows:

```bash
pks brain sessions connect --machine laptop-3f9a --label Laptop
```

It asks for the token from the page. To see what would be uploaded first, run `pks brain sessions --dry-run`.

## 2. Keep it running

```bash
pks brain sessions install
```

| Scheduler | What runs |
|---|---|
| systemd (Linux) | `watch` as a user service, restarted if it stops. A timer from an older pks is disabled and removed. |
| launchd (macOS) | `watch`, kept alive. |
| cron, Task Scheduler | One tick every 5 minutes. No live state between ticks, and no messages: run `watch` yourself for those. |

`install --dry-run` prints the script, the unit files and every command, and changes nothing. `pks brain sessions uninstall` removes it again.

On a machine without a scheduler, run `watch` in tmux:

```bash
pks brain sessions watch
```

It starts with one line that says what is running, for example `Overview: on … Messages: on for 2 folders.` The three parts are independent: an error in one is logged and the others go on.

- **Overview.** A tick every `--interval` (default `5m`) finds new and changed sessions and writes their summaries.
- **Live.** Every 5 seconds it looks at which sessions are open and when they were last active, and sends only changes. A new session triggers an early tick without model calls.
- **Messages.** Off until step 3. You can turn it on while `watch` runs; no restart is needed.

## 3. Receive messages from the page

This lets you write to an open Claude Code session from the Tråde page. It works on Linux and macOS, only for sessions that are open, and only in folders you name on the machine itself.

On the page, choose **Modtag beskeder på denne maskine**, and run the line it shows in the folder whose sessions may receive:

```bash
pks brain sessions inbox connect --machine laptop-3f9a --cwd .
```

`--cwd` covers the folder and everything below it, and can be repeated. Without it the token is stored but no session can be reached until you run `inbox enable`.

| Command | What it does |
|---|---|
| `pks brain sessions inbox enable --cwd <dir>` | Turns receiving on and allows a folder. |
| `pks brain sessions inbox allow --cwd <dir>` | Allows one more folder. `--session <id>` allows a single session. |
| `pks brain sessions inbox disallow --cwd <dir>` | Removes one again. |
| `pks brain sessions inbox disable` | Turns receiving off from the next message. |
| `pks brain sessions inbox status` | Shows the policy, whether a running `watch` receives, and the last messages. |

The page never learns which folders you allowed; it only sees which open sessions can be reached. A message is delivered at most once.

## 4. Verify

```bash
pks brain sessions status
pks brain sessions inbox status
```

The first shows the last tick, the last error and whether the service is installed. In the second, **Received by** names the running `watch`.

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Done, or stopped with Ctrl+C or SIGTERM. |
| `2` | Not connected. |
| `3` | The server refused the token. |
| `4` | Server or network error. `watch` keeps going after this one. |

## Troubleshooting

**`watch` exits with 2 or 3.** The machine is not connected, or its token was refused. Run the connect line from the page again. The installed service tries again every minute.

**"Another listener took over this machine".** A second program connected as the same machine. Only one receives at a time; restart `watch` on the one that should.

**The status says the service is from an older pks.** Run `pks brain sessions install` again to replace the timer with `watch`.

**The service stops when you log out of Linux.** User services end with the login session. `loginctl enable-linger` keeps them running.

**More detail.** `~/.pks-cli/brain/sessions/sessions.log` has one line per tick and per change.

## See also

- [pks brain](/tools/pks/brain) — the rest of the knowledge base group
- [pks brain CLI reference](/tools/pks/brain/reference) — every command and flag in the group
