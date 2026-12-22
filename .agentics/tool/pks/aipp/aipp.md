---
title: "pks aipp reference"
description: "Command reference for pks aipp — run a local, OpenAI-compatible AI endpoint that needs no key, backed by your own access to an AI platform, and serve an HTML app that uses it."
tags: [reference, cli, ai-platform, inference]
category: infrastructure
status: beta
author: Poul Kjeldager
component: pks
usage: "pks aipp <platform> [options]"
examples:
  - command: "pks aipp home.contextand.com"
    description: "Sign in, choose who pays, and start the local endpoint"
  - command: "pks aipp home.contextand.com --use alpha --app app.html"
    description: "The same without a question, and serve an HTML app that calls it"
---

`pks aipp` signs in to an AI platform as you and runs a small AI service on this machine. Programs and HTML apps on the machine call it as an ordinary OpenAI-compatible endpoint, without a key. The calls go to the platform with your own access and are paid by the project you choose.

It changes no other program's settings. To set up Codex, use `pks codex connect`.

## Synopsis

```text
pks aipp <platform> [--use <id>] [--app <file.html>] [--meetings <folder>] [--model <name>] [--alias <name>] [--port 47831] [--login] [--trust <origin>]
```

| Option | Default | Purpose |
|---|---|---|
| `<platform>` | | The platform, e.g. `home.contextand.com`. |
| `--use <id>` | asked for | The project that pays (at Home: the customer). Never chosen for you when there are several. |
| `--app <file>` | | One HTML file to serve at `/`. It is read again on each load, so an edit shows after a refresh. |
| `--meetings <folder>` | | A project folder with meetings. The app gets the tools of [meeting-tracker](https://agentics.dk/tools/meeting-tracker) for it. Needs `--app` and an installed `meeting-tracker`. |
| `-m`, `--model <name>` | the platform's | The model that the name `default` means. |
| `--alias <name>` | | One more model name that means the default, for an app that asks for a name of its own. |
| `-p`, `--port <port>` | `47831` | The port on `127.0.0.1`. |
| `--login` | off | Sign in again instead of using the sign-in from last time. |
| `--trust <origin>` | asked for | Accept a gateway on another address than the platform. |

## Endpoints

| Address | What |
|---|---|
| `GET /` | The app, when `--app` is given |
| `GET /.well-known/ai-platform` | Discovery: `ai-platform/1`, level `inference` |
| `GET /openai/v1/models` | The models of the chosen project |
| `POST /openai/v1/chat/completions` | Chat completions, streamed or not |
| `POST /openai/v1/responses` | Responses, streamed or not |
| `POST /openai/v1/audio/transcriptions` | Sound to text, as a form with `file` and `model`. The model must be named, and the platform must have one for speech |
| `POST /mcp` | The meeting tools, when `--meetings` is given |

The same calls also work under `/v1`.

From the app:

```js
const response = await fetch('/openai/v1/chat/completions', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ model: 'default', messages: [{ role: 'user', content: 'Hello' }] }),
});
const answer = (await response.json()).choices[0].message.content;
```

## Meetings

With `--meetings`, the app can call the tools of `meeting-tracker` as MCP messages. There is no session and no stream: one JSON-RPC message in a POST, one answer.

```js
const response = await fetch('/mcp', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'tracker_project_get', arguments: {} } }),
});
const project = (await response.json()).result.structuredContent;
```

The app can propose a change but not approve it. `meeting-tracker` opens its own page in the browser for that, because the app's code is often written by the agent that proposes the change. Tools that are only for meeting-tracker's own card are not listed and are refused. `/mcp` answers only the app served here: a request without an `Origin` header gets 403.

## Who can use it

There is no key, so what matters is who can reach it:

- It listens on `127.0.0.1` only. Every program on this machine can use it while it runs.
- A web page from elsewhere is refused, and so is a file opened from disk: a browser gives such a file the origin `null`, which any page can also get. Open the app at the address the command prints.
- The app's own requests may only go to this service (`Content-Security-Policy`). It is not a sandbox, so serve only a file you trust. Its scripts, styles and pictures have to be in the file itself.
- Your key is kept in memory. Your sign-in is kept in `~/.pks-cli/`, encrypted on Windows and readable by you alone elsewhere.

## Which platforms

A platform that publishes the [Agent Setup Protocol](https://agentsetupprotocol.com) works as it is. Home does not publish it yet, so pks carries a description of Home; it follows Home's own Codex installer.
