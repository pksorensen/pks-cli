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
| Access to code | A repository on the platform: that one and nothing else. On GitHub it is your choice, see [Projects on GitHub](#projects-on-github) |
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

### Projects on git.agentics.dk

A thread gets a token for the project's own repository and never a GitHub identity, awake or asleep.
Its container is connected to a credential socket that only such threads use
(`pks-credentials-<runner>-hosted`), which refuses everything about GitHub. A container from before
that is made again at the thread's next message, on the same volume.

### Projects on GitHub

The runner's owner chooses how threads reach GitHub:

| | |
| --- | --- |
| `shared` (default) | The GitHub login the runner's jobs use. Nothing to set up. A thread can use everything that login reaches, also other repositories, so everyone who can write in the project's threads can too |
| `own-app` | Only a GitHub App of your own, with an hour-long token for the project's repository. Threads never fall back to the login. Until the App works, threads for the project are refused and the reason is shown. See [Your own GitHub App](#your-own-github-app) |

```bash
pks agentics runner github-access                                 # show it for every runner here
pks agentics runner github-access owner/project --use own-app     # change it
pks agentics runner start --project owner/project --restart       # a running runner follows after a restart
```

`register` and the first `run` ask for the choice when there is a terminal to answer in. `start` and
`--no-prompt` never do.

The choice is saved with the registration in `~/.pks-cli/agentics-runners.json`. Registering again
keeps it; `unregister` forgets it. The runner says which one is in use when it starts, and
tells the platform with the capability `threads-github-app:v1` when threads use an App.
With `own-app` jobs keep the login they use today, but only a request that shows a valid job token is
answered with it.
A runner that already acts as a GitHub App, from the project's vault or `GITHUB_APP_ID`, does so for
threads as well, whatever is chosen here.

`gh` in a container is a small script in front of the real one. With an App it asks the runner for a
key to the repository every time it runs, so it never has one that has run out. With the shared login
it has no login, as before, and now says so: that login is for `git` only. A `gh` that somebody signed
in themselves is left alone.

#### Your own GitHub App

```bash
pks github app owner/repo            # make the App, or give the one you have another repository
pks github app                       # show this machine's Apps
```

1. Open the address it prints, press the button, and then **Create GitHub App** on GitHub. The form is
   filled in: a private App that may read and write code and pull requests, without a webhook. For an
   organisation you must be allowed to make Apps there.
2. Choose **Only select repositories** and pick the project's repository. The command notices it and
   checks that it can get a token.

Over ssh, forward the port it names (`ssh -L`), or paste the long `data:` line in your own browser's
address bar. The browser then ends on a `localhost` page that does not open. Copy that address and
paste it in the terminal. It is not shown.

Stop with Esc at any time and run the command again to go on. The runner looks every minute, so
threads start by themselves when the App is ready.

| | |
| --- | --- |
| One App per GitHub account | All this machine's projects on the account share it. Each token is for one repository, for an hour |
| The key | Encrypted in `~/.pks-cli/secrets.json` on this machine. It is not sent to agentics.dk or into a container. A second machine makes its own App |
| What it cannot do | Change files in `.github/workflows`, or read private submodules in other repositories |
| `gh` in a thread | Its token ends after an hour. `git` gets a new one by itself |
| Take a repository back | On the App's installation page. `pks github app` prints the address |
| Remove it | Delete the App on its settings page. `--replace` makes a new one |

Only threads use it. The runner's jobs keep their login. A thread's container that was made before the
choice was changed is made again at its next message, on the same volume. The same happens in a task
that has both thread turns and ordinary jobs: they share the files, never the container.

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
