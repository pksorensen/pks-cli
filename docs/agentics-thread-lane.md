# Agent threads

A thread is an agent that lives for days: it sleeps when it has nothing to do and wakes when
somebody writes to it. There are two ways to run threads. An ordinary project runner does it by
itself, in containers. The lane further down runs them directly on a machine, in folders you name.

## On a project's ordinary runner

`pks agentics runner start --project owner/project` also serves the project's threads, as soon as
threads are turned on for the project on the platform. There is nothing to set up on the machine.
Until then the runner asks every five minutes and says nothing.

Each thread has a container of its own, made from the project's devcontainer like a job's, and a
volume of its own, `pks-thread-<id>`, with the clone and everything the agent leaves there. The
container is kept while the thread sleeps. If it is lost, the next wake makes a new one on the same
volume. What is outside the volume, such as a package installed by hand, is then gone.

| | |
| --- | --- |
| What it needs | Linux, docker, a Claude login for the project, and `tmux`, `git`, `claude` and `npm` in the devcontainer |
| `PKS_THREADS_MAX` | Threads awake at the same time, 4 by default. 0 turns them off. They do not count against the runner's jobs. For threads that run as tasks (`thread-turns:v1`) it is the number of turns at the same time, at least 1 |
| Access to code | The project's own repository and nothing else. One on GitHub needs a GitHub App, because the alternative is the token of whoever runs the runner |
| Not for | Sponsored runners. Their projects share one Claude login, and would see each other's conversations |
| State | `~/.pks-cli/threads/<server>-<owner>-<project>`, with the same content as the lane's below, plus `places/` with each thread's container |

Restarting or updating the runner does not disturb a thread. Restarting its container or the machine
ends the wake with `host_restarted`, and the next message wakes the thread again.

A workspace that cannot be made is tried again after 1, 5 and 15 minutes. Then the wake ends with
`workspace_not_ready`. When a thread is archived its container is stopped. Nothing is removed: the
volume may hold work that was never pushed.

The runner also tells the platform which models each agent can use, as `vibecast agents choices`
prints them. The list ships with the runner, so it is there before the first thread. Change the
vibecast that threads run with by `scripts/pin-vibecast.sh X.Y.Z`: it sets the version and writes the
list that belongs to it.

**Cleaning up:** `pks` leaves thread containers and volumes alone, but docker does not. A
machine-wide `docker system prune` or `docker volume prune -a` removes them if their container is
stopped. Exclude them with `--filter label!=pks.agentics.thread`.

## The thread lane

`pks agentics runner run --threads` lets a machine run agent threads. It is one process for all
projects on the machine, beside its ordinary runners. It claims queued wakes and starts one
`vibecast thread run` for each. It never handles messages: the workers talk to the platform
themselves.

```bash
pks agentics runner run --threads --state /workspaces/threads --policy ~/.config/pks/threads.json
```

| Option | |
| --- | --- |
| `--state DIR` | Must be on a real mount. A folder in memory or in a container's own layer is refused |
| `--policy FILE` | What this machine allows, see below |
| `--server`, `--vibecast-binary` | Win over the same settings in the policy file |
| `--polling-interval` | Seconds between rounds. 2 here unless set to something other than 10 |

Sign in once per project with `pks agentics init`, or set `AGENTICS_REGISTRATION_TOKEN`. It is only
needed to register.

### Policy file

```jsonc
{
  "remote": true,                       // false refuses all remote input at once
  "server": "http://localhost:3000",    // required here or as --server
  "name": "workstation",                // shown on the platform; default is the host name
  "vibecast": "/opt/vibecast/vibecast", // default is vibecast on PATH
  "projects": ["poul/one", "poul/two"],
  "people": ["6f1c2b0e-..."],           // user ids; the page for a new thread shows yours
  "agents": ["claude"],
  "workspaces": { "main": { "folder": "/workspaces/one", "label": "Main checkout" } },
  "awakeLimit": 4                       // across all projects
}
```

The file is read again on every round. If it is missing, invalid or holds an unknown setting,
everything is refused. Folder paths are never sent to the platform, only keys and labels.

An agent can do whatever the user who runs the lane can do. That is why `people` is a list of its
own: being a member of the project is not enough. The platform says whose thread a wake is for, and
the lane ends the wake with `refused_by_policy` when that id is not listed. The log names the id. An
empty or missing list refuses everybody.

With `remote: false` the lane stops polling, claiming and starting workers. It still reports how
running workers end. Making a running worker refuse input is up to the worker, which gets the
path of the policy file in its specification.

### Restarts

Stopping the lane never stops a thread. Workers run in their own sessions, and the next lane picks
them up from the state folder:

| Path under `STATE/lane` | |
| --- | --- |
| `host.json` | Host id, registration name and the machine's secret. Without the secret nobody can report as this machine or fetch its wakes. Delete the file and the machine is a new one |
| `registrations.json` | Runner tokens, separate from the ordinary runner's |
| `wakes/` | One record for each claimed wake, kept until the platform has the result |
| `specs/` | Worker specifications with their tokens, mode 0600, deleted when the worker ends |
| `runs/` | The worker's pid, exit code and log. Kept 7 days |

A worker that is killed, as opposed to one that ends, is started again with the same generation, at
most three times in all. Only one lane can use a state folder at a time.

**systemd:** stopping a unit kills everything in it, whatever session it is in. Give the lane a unit
of its own with `KillMode=process`. The lane warns when it runs in a service.
