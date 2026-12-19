---
title: "Turn your own machine into a runner"
description: "From a fresh laptop to a self-hosted devcontainer runner in three commands: install pks, run init to check Docker and the devcontainer CLI and pick repositories, then start."
tags: [how-to, github, runner, devcontainer, setup, wsl]
category: infrastructure
icon: rocket
status: stable
author: Poul Kjeldager
component: pks
usage: "pks github runner init [options]"
examples:
  - command: "pks github runner init"
    description: "Check the machine, sign in, and pick repositories in the terminal"
  - command: "pks github runner init --enable owner/repo"
    description: "Switch one repository on without the picker"
  - command: "pks github runner init --disable owner/repo"
    description: "Switch one repository off; its settings are kept"
  - command: "pks github runner init --all"
    description: "Also offer repositories without a devcontainer definition"
---

Any machine with Docker can run your GitHub Actions jobs: one devcontainer per job, built from the repository's own `.devcontainer`. You do not need a server. Three commands get you there:

```bash
curl -fsSL https://agentics.dk/install/pks-cli.sh | bash   # 1. install
pks github runner init                                      # 2. check, sign in, pick repos
pks github runner start                                     # 3. take jobs
```

## 1. Install pks

On Linux and macOS:

```bash
curl -fsSL https://agentics.dk/install/pks-cli.sh | bash
```

The installer puts `pks` in `~/.local/bin` and adds that folder to your `PATH`. Open a new shell, or run the `export` line it prints, then check with `pks --version`.

On **Windows** the runner itself always runs inside WSL2, because a job reaches your git credentials through a Unix socket mounted into a Linux container. You can install pks in PowerShell and run `pks github runner init` there: it sets up WSL2 for you and continues inside it (see [Windows laptops](#windows-laptops-wsl2) below).

## 2. Run init

```bash
pks github runner init
```

`init` does four things and explains each problem it finds:

1. **Checks the machine.** Docker must be installed and the daemon must answer. The `devcontainer` CLI must be on `PATH`. If it is missing and `npm` is present, init offers to run `npm install -g @devcontainers/cli` for you. Add `--yes` to install without asking. Docker is never installed for you; init prints the command instead.
2. **Signs you in to GitHub** with a device code: open the URL, type the code. If you are already signed in, it skips this step.
3. **Lists the repositories this machine can serve.** These are the repositories the Agentics Live GitHub App is installed on where you are **admin**, because GitHub issues runner tokens to admins only. They must also have a `.devcontainer/devcontainer.json` or `.devcontainer.json`, the two places `devcontainer up` looks by default. init shows how many repositories it hid and why. `--all` also offers the ones without a devcontainer.
4. **Lets you switch repositories on and off.** Space toggles a repository and Enter saves. Repositories that are already on start out ticked.

Turning a repository off keeps its registration and sets it to disabled, so labels, Expo access and deploy repositories survive. Turn it on again and you get the same registration back. A registration for a repository that is not in the list (for example, the App no longer sees it) is never changed by init.

Without a terminal, for example in a script, init prints a table and changes nothing. Use `--enable` and `--disable` there instead. Both flags can be repeated.

If the list is empty, the App is not installed where you think it is. Install it, or add repositories to it, at <https://github.com/apps/agentics-live/installations/select_target> and run init again.

## 3. Start the runner

```bash
pks github runner start
```

The runner keeps this terminal until you press Ctrl+C, then waits for the running jobs to finish. `--max-jobs 2` lets two jobs run at once and remembers the setting; with plenty of RAM you can raise it, since each job is its own devcontainer.

A workflow only lands on your machine if it asks for the label:

```yaml
jobs:
  build:
    runs-on: [self-hosted, devcontainer-runner]
```

If `start` sits idle, check that label first. To stop the runner, use Ctrl+C in its own terminal. `pks github runner stop` and `status` in another terminal do not reach a running daemon.

## Windows laptops (WSL2)

The runner runs inside an Ubuntu WSL2 distribution: `Ubuntu`, or an existing `Ubuntu-24.04` (or other `Ubuntu-*`) if you already have one. Run `pks github runner init` in PowerShell and it does the setup below for you. It asks which container engine to use:

| Choice | What it is |
| --- | --- |
| **Docker Engine in WSL2** (recommended) | Docker Engine installed inside Ubuntu with `get.docker.com`. Free for any use, no Docker Desktop. |
| **Podman in WSL2** (experimental) | `podman` plus `podman-docker`, so the runner's `docker` commands reach Podman. |
| **Docker Desktop** | Its WSL integration for Ubuntu. Init installs it with winget and stops so you can turn on *Settings → Resources → WSL integration → Ubuntu*. |

Pass `--engine engine|podman|desktop` to choose without the prompt. Init first lists every step: installing WSL (followed by a restart), `wsl --update`, Ubuntu (you pick a Linux user name and password), systemd in `/etc/wsl.conf`, the engine, the docker group, Node.js with the devcontainer CLI, and pks inside Ubuntu. It asks before each step. When Ubuntu is ready, it runs `pks github runner init` inside Ubuntu with the same arguments, and the GitHub sign-in and repository choice happen there. Run it again after a restart; it skips everything that is already in place. Your repositories and builds live in Ubuntu's own file system, not on `C:`.

The manual steps below do the same by hand on a fresh Windows 11 machine.

**1. In PowerShell as administrator:**

```powershell
wsl --install -d Ubuntu-24.04
```

Restart if asked, open **Ubuntu** from the Start menu, and create your Linux user.

**2. Give WSL more of the machine (optional).** By default WSL may use half of the RAM. To raise that, create `%UserProfile%\.wslconfig`:

```ini
[wsl2]
memory=48GB
processors=12
```

Then run `wsl --shutdown` in PowerShell and open Ubuntu again.

**3. In Ubuntu, install Docker Engine and Node.js:**

```bash
curl -fsSL https://get.docker.com | sh
sudo usermod -aG docker $USER

curl -fsSL https://deb.nodesource.com/setup_22.x | sudo -E bash -
sudo apt-get install -y nodejs
npm config set prefix ~/.local      # global npm installs without sudo
```

Close Ubuntu, run `wsl --shutdown` in PowerShell, and open Ubuntu again so the `docker` group applies. `docker run --rm hello-world` should now work without `sudo`. New Ubuntu WSL distributions run systemd, so the Docker daemon starts by itself.

Docker Desktop with WSL integration also works, but Docker Engine inside WSL is free for any use and has one less moving part.

**4. Continue with the three commands at the top of this page**, inside Ubuntu.

The runner only takes jobs while Ubuntu is open and `start` is running. If the laptop sleeps, jobs wait in GitHub's queue until it wakes up.

## Next steps

- [Run the runner daemon](/tools/pks/github/runner/start): pre-flight checks, concurrency, logs and shutdown
- [Register a repository with the runner](/tools/pks/github/runner/register): one repository at a time, with labels, Expo and deploy repositories
- [Self-hosted devcontainer runner](/tools/pks/github/runner): how the pieces fit together
