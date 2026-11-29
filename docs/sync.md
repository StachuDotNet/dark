# Sync

Sync keeps several stores in step through one hub. A store is the SQLite file holding a machine's
op log, commits and branches. The hub is a store too, run as `dark sync serve`; every other store
syncs through it and never with another directly. Drafts go only to their owner's stores, and
commits go to everyone.

## Two machines on a tailnet

On the machine that is the hub:

```bash
dark sync serve --bind 0.0.0.0          # port 7750; one JSON line per request on stdout
dark sync token new me                  # prints a token, once
```

On each other machine:

```bash
dark config set http.private on         # a tailnet address is a private one
echo "$TOKEN" | dark sync add http://hub.tailnet-name.ts.net:7750
dark sync                               # how it stands; `dark status` says it in one line
```

`add` syncs once, then leaves a background `dark sync watch` that syncs about once a second.
`dark sync now` syncs once in the foreground, and `dark sync off` stops. Plain `http://` is taken
only for a tailnet (`*.ts.net`, 100.64.0.0/10) or this machine; anything else needs `https://`.

## What travels

Every change to the op log, the commits, the branches and the conflict records is journalled by
triggers in `sync_journal`. An exchange sends the entries past the other side's cursor and the
rows they name; the first exchange between two stores compares what each holds instead. Applying
is one transaction with the fold, and applying the same changes twice changes nothing, so an
exchange cut short resumes from its cursors and a repeated one costs bytes, not correctness.

A name both stores changed while apart is a conflict. Each store finds it when the other's change
arrives (`Darklang.Sync.Conflicts`), records it under the same id with the same winner (the later
stamp), and keeps both versions. `dark conflicts` shows both; settling one (override, ack) settles
the same record on every store.

## Backups

Put a store or the hub back with `dark backups restore`: the restored store takes a new
`instance.id`, so the other side meets it as new and both send what the other lacks, removals
included. A file copied over `data.db` keeps the old id, and the other side would trust cursors
from after the copy was taken.

## Where things are

| | |
|---|---|
| `packages/darklang/sync/store.dark` | the store calls (F#: `LibDB/SyncStore.fs`), trusted CLI only |
| `packages/darklang/sync/session.dark` | one exchange, as decisions over records |
| `packages/darklang/sync/conflicts.dark` | which incoming changes conflict |
| `packages/darklang/sync/hub.dark` | the server, tokens, the hub's record of each store |
| `packages/darklang/sync/client.dark` | the store's side: link, HTTP, watcher, status line |
| `packages/darklang/cli/sync.dark` | `dark sync` |

Beside the store, in `~/.darklang/sync/`: `link.json` and `token` on a store that syncs,
`tokens.json` and `peers/` on a hub, `state.json` and `watch.log` from the watcher. Only a token's
SHA-256 is kept on the hub.
