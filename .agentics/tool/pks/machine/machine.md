---
title: "Connect to your machines with phone approval"
description: "Enroll a Windows or Linux machine, then use SFTP, copy files or open SSH over Tailscale with a short-lived certificate."
tags: [how-to, machine, ssh, tailscale, sftp, consent]
category: infrastructure
icon: server
status: stable
author: Poul Kjeldager
component: pks
usage: "pks machine <command> [options]"
examples:
  - command: "pks machine enroll --dry-run"
    description: "Review the changes on the destination machine"
  - command: "pks machine list"
    description: "Compare the signer registry and your tailnet"
  - command: "pks machine connect lab"
    description: "Request approval and open SFTP"
  - command: "pks machine copy report.txt lab:/files/report.txt"
    description: "Upload a report to a files-only Linux machine"
  - command: "pks machine unenroll --keep-user"
    description: "Remove access but keep the local account and files"
---

`pks machine` lets you approve access to a computer on your phone. Enroll **on the destination**. Connect and copy **from another computer on the same tailnet**. The default `files` profile allows file transfer, not a shell.

Install [Tailscale](https://tailscale.com/download) on the connecting computer, plus the OpenSSH client. On the machine you enroll, `pks machine enroll` offers to install Tailscale if it is missing: the plan shows the exact command and nothing runs until you answer yes. On Windows it uses `winget install --id Tailscale.Tailscale --exact`, falling back to the installer from pkgs.tailscale.com, which it runs only if the file is validly signed by Tailscale Inc. On Linux it runs `curl -fsSL https://tailscale.com/install.sh | sh`. Set up phone approval in pks-agent-consent. Sign in with `pks agentics init` as the user who runs each command. The CLI uses that access token first, then `PKS_SIGNER_TOKEN`. If the token has no usable `preferred_username`, add `--owner alice`. The signer defaults to `https://signer.agentics.dk`; use `PKS_SIGNER_URL` or `--signer` only for a trusted signer.

## 1. Enroll the destination

Keep a separate administrator session open. Use a dedicated folder and account. The machine name defaults to the lowercase, sanitized hostname. If you specify `--name`, use the device hostname or its unique Tailscale DNS label so clients can find it. Use `--label` for a friendly name on the phone.

**Windows — administrator PowerShell:**

```powershell
pks agentics init
pks machine enroll --label "Lab PC" --dry-run
pks machine enroll --label "Lab PC"
```

The plan can install Windows OpenSSH Server, set automatic startup and start `sshd`. It creates a separate non-admin account, `sa-agentics`, that connections log in as, and grants it Modify on `%USERPROFILE%\.pks` by default and scopes the `pks-machine-ssh` rule to TCP 22 on Tailscale from `100.64.0.0/10`. Review other firewall policies and make sure no other rule exposes SSH. A previously enabled standard OpenSSH rule is disabled during enrollment.

**Linux — with sudo:**

Install `openssh-server` using your package manager. Restrict TCP 22 to Tailscale in your firewall yourself; the CLI does not change Linux firewall rules. Sign in as root for the following commands (`sudo` may use a different home and environment).

```bash
sudo pks agentics init
sudo pks machine enroll --dry-run
sudo pks machine enroll
```

The default `/srv/pks` is owned by root with mode `0755`; it cannot live in your home directory, because sshd's `ChrootDirectory` requires every path component to be root-owned. Upload to `/files` inside the files-only chroot, which is `/srv/pks/files` on the host. Set `--folder` to use another absolute path.

In a terminal, enroll asks for the machine name, label, folder and access first (Enter keeps the suggestion), shows the plan, and then asks before each step. Saying no stops there; run enroll again to continue. `--yes` applies the whole plan without asking, and `--dry-run` only shows it. On Windows, upload to the root of the SFTP folder instead.

Check the table before confirming. If Tailscale is not already running, follow the login URL. The machine joins the tailnet as your user. First registration creates the owner's CA. The CLI installs the public CA and principal `pks.<name>`, validates the configuration with `sshd -t` and restarts SSH. A failed validation rolls back the SSH files. Repeating the same enrollment shows any changes still needed.

`--dry-run` never applies a plan. Without a terminal both enrollment and removal only show the plan unless you pass `-y`.

## 2. Connect or copy

```bash
pks machine list
pks machine connect lab --reason "Check the report"
pks machine copy report.txt lab:/files/report.txt --reason "Upload report"
pks machine copy lab:/files/report.txt ./download.txt
```

Name the machine by its enrolled name, by the label shown on your phone (`"Lab PC"` or `lab-pc`), or by its Tailscale name. `pks machine list` shows all three. A Windows machine enrolled before 7.33.2 was registered under its 15-character NetBIOS name; it is still found.

`list` marks devices found only in the signer or only on the tailnet. `connect` defaults to interactive SFTP. For `copy`, exactly one path must start with `machine:`. Verify the SSH host fingerprint on first connection. Approve the machine, profile and key on your phone. Use `--timeout 60` to change the approval wait from 120 seconds; it does not limit the session length.

To allow commands or a shell, explicitly enroll with `--profiles files,command,shell` on the destination. **This removes the files-only chroot.** Use actual host paths for file transfers. `command` allows arbitrary commands without a PTY; it is not a sandbox. `shell` permits a terminal.

```bash
pks machine connect lab --profile command --reason "Check hostname" -- hostname
pks machine connect lab --profile shell --reason "Inspect build output"
```

## 3. Remove access

Run `pks machine unenroll` on the destination in administrator PowerShell, or `sudo pks machine unenroll` on Linux. Review the plan. It uses `C:\ProgramData\pks\machine.json` or `/etc/pks/machine.json` to remove managed SSH settings, restore firewall rules, delete the registration and undo only the account, directories and Tailscale login it created. Non-empty directories are kept. Use `--keep-user` to keep the account and folder, or `--keep-tailscale` to stay signed in. OpenSSH itself stays installed.

## Security model

Each CLI connection requests a new Ed25519 certificate. Only the public key goes to the signer. The local client deletes the temporary key and certificate when it exits, including on Ctrl+C. Phone approval authorizes **one issuance**. The certificate and key can authenticate until the certificate expires (five minutes by default); expiry and removing the signer registration do not terminate an existing session. Use tailnet access policies and host firewall rules as well as certificate authentication.
