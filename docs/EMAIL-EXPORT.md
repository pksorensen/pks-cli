# `pks email export`

Pulls mail out of Microsoft 365 into markdown on disk, one directory per
conversation, so it can be read, grepped and kept as evidence.

```bash
pks ms-graph register --client-id <app-id> --tenant-id <tenant-id>
pks email export --mailbox info@example.com --folder sentitems --after 2024-06-01 -o ./mail/info
```

## Several tenants: profiles

pks can hold more than one Graph sign-in. Each **profile** has its own client id,
tenant, token and (for a confidential-client app registration) client secret, so
signing in to a second organisation no longer replaces the first:

```bash
pks ms-graph register --profile kjeldager --client-id <app-id> --tenant-id <tenant-id>
pks ms-graph register --profile ctx --browser --client-id <app-id> --tenant-id <tenant-id>
pks ms-graph list
pks email export --profile kjeldager -m poul@example.com -o ./mail/poul
```

`--profile` (or `-p`) works on `ms-graph register`, `email export` and
`email draft`; `PKS_MSGRAPH_PROFILE` sets it for a whole shell. No profile is the
sign-in pks always had, under the original keys, so an existing setup keeps
working. A browser sign-in started with `PKS_MSGRAPH_CLIENT_SECRET` keeps that
secret in the pks secret store for its profile and sends it on every refresh;
without it Entra answers the refresh with `AADSTS7000218`. A device-code sign-in
clears any stored secret for its profile.

## Authentication

Device code, delegated. The scopes are `Mail.Read`, `Mail.ReadBasic`,
`User.Read`, `offline_access` — the export sees exactly what the signed-in user
sees, and nothing else.

This is deliberate. The alternative — an app registration with the
*application* permission `Mail.Read` — reads **every mailbox in the tenant**
unless someone remembers to run `New-ApplicationAccessPolicy` in Exchange Online
PowerShell. Delegated access has the boundary built into the model instead of
bolted on afterwards.

To read a mailbox that is not your own, take FullAccess on it once:

```powershell
Add-MailboxPermission -Identity info@example.com -User you@example.com `
  -AccessRights FullAccess -InheritanceType All
```

Then pass `--mailbox info@example.com`. Without the permission Graph answers 403,
which is the correct answer.

## Layout

`--layout thread` (the default) groups by conversation, because a conversation is
the unit you actually reason about — *was it sent, did they reply*:

```
<out>/
  messages.csv                                   index of every message exported
  threads/<subject-slug>-<digest>/
    thread.md                                    participants, timeline, who spoke last
    20251023-103200-out.md                       one message
    20251023-103200-out.attachments/
      <sha256>.pdf
      manifest.csv
    20251028-091500-in.md
```

`--layout date` keeps the older `raw/yyyy/MM/dd/` structure.

The directory digest comes from `conversationId`, which Graph guarantees only
**within one mailbox**. The same thread seen from two mailboxes gets two
directories. Stitching them together needs the `In-Reply-To` and `References`
headers, which the export records in each message's frontmatter and in
`messages.csv` — a second pass over that file, not something the export does for
you. Pass `--no-message-headers` to skip fetching them if a tenant objects.

Direction (`-out` / `-in`) is decided by comparing the sender to `--mailbox`.
Without `--mailbox` it falls back to whether the folder name contains "sent".

## Attachments

**An attachment's file name is written by whoever sent the mail.** It is never
used to build a path. Every attachment is stored under its own SHA-256 with an
extension taken from an allow-list of content types, and the sender's name
survives only as text in `manifest.csv` and in the message markdown.

That single rule removes path traversal (`../../../.ssh/authorized_keys`),
absolute paths (which `Path.Combine` honours by discarding the base directory),
Windows reserved device names, unicode look-alikes and dangerous extensions —
without having to enumerate them. It is also why the export writes blobs rather
than a zip: a zip has to be extracted to be useful, and extraction is where the
same bug reappears as zip-slip.

Defaults:

| Flag | Default | Effect |
| --- | --- | --- |
| `--include-inline` | off | inline images (signature logos) are skipped |
| `--max-attachment-size <MB>` | 25 | larger attachments are recorded, not written |
| `--max-total-size <MB>` | 500 | ceiling for one run |
| `--allow-types <TYPES>` | safe list | comma-separated content types, or `all` |
| `--no-attachments` | off | metadata only |

The safe list covers pdf, common images, plain text, csv, json, rfc822 and the
non-macro Office formats. Macro-enabled formats are deliberately absent.
`--allow-types all` writes everything, but anything off the list still lands as
`.bin` — opting in cannot produce an executable extension.

Every attachment appears in `manifest.csv` whether or not it was written, with
the reason. Nothing disappears silently.

Files are written `0600` on unix.

## The body is untrusted too

Message bodies are written by the sender. Each exported file carries
`content_is_untrusted: true` in its frontmatter and a banner above the body,
because the realistic attack on an AI-assisted workflow is not an executable that
cannot run — it is text shaped to look like an instruction.

Treat an export directory as data. Do not put it anywhere that is loaded into a
model's context automatically.

## Scopes

Reading someone else's mailbox over `/users/{upn}/messages` needs the delegated
scope **`Mail.Read.Shared`** on top of `Mail.Read` — `Mail.Read` alone covers the
signed-in user's own mailbox and nothing more. Both are requested by
`pks ms-graph register`. Holding `FullAccess` on the mailbox in Exchange Online is
necessary but not sufficient; without the shared scope Graph answers 403. After
adding a scope the cached token is stale — re-run `ms-graph register`.

## Git

Every export writes a `.gitignore` containing `*` into the output directory unless
`--no-gitignore` is passed. The pattern covers the ignore file itself, so the whole
export is invisible to git rather than surfacing as one untracked file. An existing
`.gitignore` is never overwritten. Delete the file to commit the export deliberately.

## Whole-mailbox export

**`--folder all` is the default.** Inbox-only is the wrong default for an evidence
pull: filed correspondence usually lives in Archive or a hand-made folder, and a
thread that was cleaned up sits in Deleted Items. `all` reads the mailbox-wide
message collection — every folder, children included, plus Deleted Items
and Junk.

With `all`, the folder each message came from is resolved once from
`parentFolderId` and written as `folder:` in the front matter and as the last
column of `messages.csv`, so provenance survives ("this was in Deleted Items" is
itself evidence). Direction is taken from `--mailbox` rather than the folder name,
which is why passing `--mailbox` matters more here than in a single-folder run.

## Progress

The fetch phase is the long one — a whole mailbox is thousands of messages paged
100 at a time — and it happens before a total is known. The service therefore
reports paging progress as `Phase = "Fetching"` with free text in `Detail`, which
the command renders instead of a static `0/0`. Anything originating from the
mailbox is passed through `Markup.Escape` before it reaches the console: a subject
line containing `[` would otherwise be parsed as Spectre markup and throw.

## Pipeline

Messages are not buffered. `IMsGraphEmailService.StreamMessagesAsync` yields each
Graph page as it arrives, and the export service pumps that into a **bounded
`Channel<MsGraphMessage>`** (200 slots) with the writer on its own task. Two
consequences worth keeping:

- **Overlap.** Page *N+1* is in flight while page *N* is being written and its
  attachments downloaded. The attachment fetch is a second HTTP round trip per
  message and dominates the wall clock, so this is most of the speedup.
- **Backpressure.** The channel is bounded with `FullMode = Wait`, so a fast
  producer cannot pull a whole mailbox into memory — it blocks once the buffer is
  full. An unbounded channel would reintroduce exactly the problem streaming was
  meant to solve.

A failure mid-stream completes the channel with the exception, which surfaces on
the reader's next read. Everything already written stays on disk and stays in
`messages.csv`; only the remainder is lost. `ExportAsync` awaits the producer
afterwards so its exception is never left unobserved.

## Resume

Each run appends every exported message id to `.exported-ids.txt` in the output
directory and flushes immediately, so an interrupted export costs at most the
message in flight. The next run loads that ledger and skips known ids **before**
the attachment round trip — the expensive half of re-exporting something already
on disk. A message found on disk but missing from the ledger is added to it, so an
export made before the ledger existed still teaches it. `--no-resume` re-exports
everything.

`.export-state.json` records the mailbox, folder, last run and the newest
`receivedDateTime` seen. `--incremental` uses that timestamp as the query's lower
bound, which skips the paging entirely — fast, but blind to an older message filed
into the mailbox since the last run, so it is off by default.

## Nulls from Graph

Graph sends explicit JSON nulls for `subject`, `importance`, `toRecipients` and
friends. `System.Text.Json` writes that null straight over a property initializer,
so `public string Subject { get; set; } = string.Empty;` is not the guarantee it
looks like. The message and attachment models coalesce in their setters instead;
one null subject in ten thousand messages otherwise takes that message out of the
export with a `NullReferenceException`.

## Attachment policy

Three tiers, decided from the content type:

1. **Known-safe** (PDF, images, Office, text, eml) — stored with the matching
   extension.
2. **Executable or macro-bearing** (`x-msdownload`, `x-sh`, `.docm`/`.xlsm` family,
   `hta`, …) — never stored. Checked *before* `--allow-types`, so opting into
   everything widens what is readable and cannot be used to talk the tool into
   saving a payload.
3. **Everything else** — stored as an inert blob. `--skip-unknown-types` drops
   them instead.

Tier 3 is the one that matters in practice: in a real mailbox, 358 supplier
invoices arrived as `application/octet-stream` and an allow-list-only policy
dropped every one of them. The defence was never the content type — the file is
named by its SHA-256 and given an extension *we* choose, mode 0600, with the
sender's original name recorded in `manifest.csv` as text. So an unknown type is
stored, and its extension is sniffed from the magic bytes (`%PDF`, `PK\x03\x04`,
`\xFF\xD8\xFF`, …) falling back to `.bin`. `MZ` deliberately has no mapping.

`--max-total-size` is a per-run budget, default 500 MB, and `0` removes it. When
it is hit the remaining attachments are recorded in `manifest.csv` with reason
`export attachment budget exhausted` — a silent truncation otherwise looks like a
mailbox with no attachments.

`--retry-held-back` re-exports only the messages whose manifest records something
held back for a recoverable reason, so raising a limit or loosening the policy
does not mean re-pulling the mailbox. Item and reference attachments are excluded:
they carry no bytes, and no setting brings them back.
