# `pks email draft` — markdown letters into Outlook drafts

Composes a message into a Microsoft 365 mailbox's **Drafts** folder from a markdown
file with YAML front matter. It does not send. A person opens Outlook, reads the
letter, and presses Send.

That restriction is the point of the command, and it is enforced twice:

- The token this CLI registers asks for `Mail.ReadWrite` and **not** `Mail.Send`.
  Without that scope, nothing signed in through `pks` can put mail on the wire.
- The command reads the stored scopes before it writes anything and **refuses to
  run** if it ever finds `Mail.Send` there.

## The letter format

```markdown
---
title: 01 — Stilling Køl & El ApS
to: pn@stilling-koel-el.dk
cc: [info@example.com, someone@example.com]
subject: Two unpaid invoices
attachments:
  - 01-stilling-koel-el-bilag/Faktura-1206.pdf
  - 01-stilling-koel-el-bilag/Faktura-1249.pdf
skip: false
amount: 34.990,00 kr.
---

Hi Peter

The mail body. Ordinary markdown — paragraphs, **bold**, lists, pipe tables.

Kind regards
A Name
---

## Notes

Anything below the horizontal rule stays out of the mail.
```

**The body is everything between the front matter and the first horizontal rule.**
That is the whole layout rule, and it is what lets a letter carry its own briefing,
audit trail or call notes in the same file without any risk of them being mailed.

| Key | Meaning |
| --- | --- |
| `to` | Required. One address, an inline list, or a dash list. `Name <a@b.dk>` works — anything that is not an address is dropped |
| `cc`, `bcc` | Same forms as `to` |
| `subject` | Required |
| `attachments` | Paths relative to the letter. A missing file aborts the whole run before anything is created |
| `reply-to` | Optional single address |
| `in-reply-to` | Optional. The `internetMessageId` of the mail this letter answers, angle brackets and all. Set it and the letter is composed **inside that thread** via Graph's `createReply` instead of as a new mail. Everything after the value is a comment, as with `skip` |
| `skip` | `true` leaves the letter out when the command is pointed at a directory. Everything after the value is a comment: `skip: true   # price not confirmed yet` |
| `sent` | Written by `pks email sent`, not by hand. Its presence means the letter has left and is what makes that command safe to re-run |

Unknown keys are ignored, which is deliberate: amounts, invoice numbers and
reconciliation notes belong next to the letter they describe.

Values are read with a deliberately small YAML reader — scalars, inline `[a, b]`
lists, dash lists and `|`/`>` block scalars. It fails loudly rather than guessing.


### Replying inside a thread

A subject that starts with `SV:` does not thread anything. Mail clients thread on
the conversation headers, so a reply has to be created from the message it
answers:

```yaml
in-reply-to: "<GV2P251MB0993...@...OUTLOOK.COM>"   # his mail of 01-09 18:40
```

The id is the `internetMessageId` column of a `pks email export` — copy it
verbatim. The command then asks Graph for a reply draft, which arrives already
addressed to the original sender, already subjected, and already carrying the
quoted history; the letter's own text is placed **above** the quote, and `cc`,
`bcc` and `reply-to` are patched in from the front matter. The subject in the
front matter is not used for the draft itself, only for the duplicate check.

Two consequences worth knowing:

- The reply is created in the mailbox that **holds the original mail**. Point
  `--mailbox` at that one, or the lookup fails with a message saying so.
- The duplicate check still keys on subject and recipient, so re-running after
  adding `in-reply-to` to a letter that was already composed reports it as
  already there. Use `--force`, then delete the older, unthreaded draft in
  Outlook.

## Rendering

Markdown becomes HTML with Markdig: pipe tables, autolinks, and **soft line breaks
rendered as hard ones** — a signature block is written as consecutive lines and
means them. Tables get inline borders, because a mail client has no stylesheet to
fall back on. Graph stores one HTML body per message; Outlook derives the
plain-text alternative when the message is sent.

Use `--show-html` to print exactly what would reach the mailbox.

## Use

```bash
# first time, or after the scope set changed — this one is interactive
pks ms-graph register --force --profile <name> --client-id <app-id> --tenant-id <tenant-id>   # see EMAIL-EXPORT.md → profiles

# see what would happen; contacts nothing
pks email draft ./letters --dry-run
pks email draft ./letters/01-letter.md --dry-run --show-html

# compose into your own mailbox
pks email draft ./letters

# compose into a mailbox you hold FullAccess on
pks email draft ./letters --mailbox someone@example.com
```

| Option | |
| --- | --- |
| `-m, --mailbox <UPN>` | Mailbox to compose in. Defaults to the signed-in user; anything else needs FullAccess and `Mail.ReadWrite.Shared` |
| `--dry-run` | Parse, resolve attachments, render, print. No network |
| `--show-html` | Print the rendered HTML |
| `--only <NAMES>` | Comma-separated file-name prefixes, e.g. `07,08,09` |
| `--force` | Create even when Drafts already holds the same letter |

## Repeat runs

Before writing, the command lists what is already in Drafts and skips any letter
that is there. A letter is "there" when a draft has **the same subject and all of
the same recipients** — subject alone is not identity, because a batch of letters
routinely shares one subject and differs only in who it goes to. Graph cannot
`$filter` on custom internet headers, so this is the cheapest identity available;
a stricter version would stamp a `singleValueExtendedProperty` and filter on that.

## Closing the loop — `pks email sent`

`draft` composes; a human presses Send; `pks email sent` reads Sent Items back and
records what actually left. For each letter it finds a match for, it writes

```yaml
sent: 2026-09-01 13:10
```

into the front matter and moves the file to an archive folder (`sendt/` by
default), rewriting relative `attachments:` paths so they still resolve from where
the letter lands. Nothing but front-matter lines is touched — the body is the
thing that was reviewed before it was sent, and it comes out byte for byte
unchanged.

```bash
pks email sent ./letters --mailbox someone@example.com --after 2026-08-30 --dry-run
pks email sent ./letters --mailbox someone@example.com --after 2026-08-30
```

| Option | |
| --- | --- |
| `-m, --mailbox <UPN>` | Mailbox the letters were sent from |
| `--after <DATE>` | Only look at mail sent on or after this date. Defaults to 30 days ago |
| `--archive <DIR>` | Where to move sent letters, relative to the letter. Defaults to `sendt` |
| `--no-archive` | Stamp the date, leave the file where it is |
| `--dry-run` | Report the matches, change no file |
| `--only <NAMES>` | Comma-separated file-name prefixes |

Matching is the same subject-plus-recipient rule as the repeat-run check, and the
earliest match wins: resending leaves two copies in Sent Items, and the date worth
recording is the day the recipient first had it. A letter with no match is
reported and left alone — it has not gone out. A letter carrying `skip: true` is
reported as deliberately unsent rather than passed over in silence, and a letter
that already has a `sent:` line is left as it is, so the command is safe to re-run.

Against the mailbox this command is strictly read-only; everything it writes is a
local file.

## App registration

Delegated permissions:

- `User.Read`, `Mail.Read`, `Mail.ReadBasic` — the read side
- `Mail.Read.Shared`, `Mail.ReadWrite.Shared` — required for `--mailbox` other than your own
- `Mail.ReadWrite` — required to write a draft
- **not** `Mail.Send`

"Allow public client flows" must be **Yes** for the device-code sign-in.
