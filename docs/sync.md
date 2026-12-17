# Sync

Sync keeps several stores in step through one hub. A store is the SQLite file holding a machine's
op log, commits and branches. The hub is a store too, run as `dark sync serve`; every other store
syncs through it and never with another directly. Drafts go only to their owner's stores, and
commits go to everyone.

## Two machines on a tailnet

On the machine that is the hub:

```bash
dark sync serve --bind 100.101.102.103  # its tailnet address; port 7750
dark sync token new me                  # prints a token, once
dark sync stores                        # each store that syncs here, how far behind, when last seen
```

On each other machine:

```bash
dark config set http.private on         # a tailnet address is a private one
dark sync add http://hub.tailnet-name.ts.net:7750   # asks for the token; or pipe it in
dark sync                               # how it stands; `dark status` says it in one line
```

`add` syncs once and keeps the token and link only if the hub took them, then leaves a background
`dark sync watch` that syncs about once a second. A hub that turns the store away (a revoked
token, another build) stops the watcher. `dark sync now` syncs once in the foreground, `dark sync
log` says what arrived, what went and when the hub was out of reach, and `dark sync off` stops.
Plain `http://` is taken only for a tailnet (`*.ts.net`, 100.64.0.0/10, fd7a:115c:a1e0::/48) or this machine; anything
else needs `https://`.

## What travels

Every change to the op log, the commits, the branches and the conflict records is journalled by
triggers in `sync_journal`. An exchange sends the entries past the other side's cursor and the
rows they name; the first exchange between two stores compares what each holds instead. Applying
is one transaction with the fold, and applying the same changes twice changes nothing, so an
exchange cut short resumes from its cursors and a repeated one costs bytes, not correctness. An op
that arrives before the definition it needs (a name bound to a function not here yet, or a function
calling one) waits in the log, unapplied, until the definition comes.

A name both stores changed while apart is a conflict. Each store finds it when the other's change
arrives (`Darklang.Sync.Conflicts`), records it under the same id with the same winner (the later
stamp), and keeps both versions. `dark conflicts` shows both; settling one (override, ack) settles
the same record on every store.

Work is named by its person. The hub stamps each op and commit a store pushes with the person its
token names, the first time it hears of it, and every store keeps that (`sync_authors`). Both
sides of a conflict, `dark sync log` ("took from alice: ...") and `dark commits` ("· alice") name
whose work it is; your own reads as yours.

What the background sync did that someone should hear (conflicts it recorded, a name that changed
under your work, the hub turning the store away, a long outage) is kept as data in `state.json`.
The next command says each one once on stderr, terminal or not, and `dark sync inbox` lists them
(`--json` for a program), unread until listed; `dark sync` counts the unread ones.

A one-leaf edit carries an op for every caller that followed it. What arrives is told by the edit,
with its callers counted ("took Me.Shop.rate (6 callers followed)"), "changed under your" lines
come from edits only, and `dark show <commit>` folds the followed names into one line.

Another person's branch (`bob/feature`) is yours to work on too: switch onto it, commit, and the
commit reaches bob's `feature`, named as yours. Drafts on it stay on your own stores, as any draft.

## Versions

`hello` carries what each side speaks: the sync wire, the format ops are written in, a fingerprint
of how content hashes, and the build. Two stores that differ in any of the first three would
misread each other's ops, so the hub refuses and the store refuses the hub, and the message names
the side to update. Builds that differ only in their commit sync.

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
`tokens.json` and `peers/` on a hub, `state.json`, `log` and `watch.log` from the watcher. Only a
token's SHA-256 is kept on the hub.
