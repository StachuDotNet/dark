# Sync

Sync keeps several stores in step through one hub. A store is the SQLite file holding a machine's
op log, commits and branches. The hub is a store too, run as `dark sync serve`; every other store
syncs through it and never with another directly. Drafts go only to their owner's stores, and
commits go to everyone.

## Two machines on a tailnet

On the machine that is the hub:

```bash
dark sync serve --bind 100.101.102.103  # its tailnet address; port 7750
dark sync token new me                  # prints a token, once, and the `dark sync add` line to run
dark sync stores                        # each store that syncs here, how far behind, when last seen
```

On each other machine:

```bash
dark sync add http://100.101.102.103:7750   # the line `token new` printed; asks for the token
dark sync                               # how it stands; `dark status` says it in one line
```

`add` syncs once and keeps the token and link only if the hub took them, then leaves a background
`dark sync watch` that syncs about once a second. A hub that turns the store away (a revoked
token, another build) stops the watcher. `dark sync now` syncs once in the foreground, `dark sync
log` says what arrived, what went and when the hub was out of reach, and `dark sync off` stops.
A watcher that died with the machine is started again by the next `dark` command.

Plain `http://` is taken only for a tailnet (`*.ts.net`, 100.64.0.0/10, fd7a:115c:a1e0::/48) or this
machine; anything else needs `https://`. The hub you named in `add` is reachable on those addresses
without turning on `http.private` (`sync.hub`); nothing else is.

## What travels

Every write to a store is a record in its mirror log (`LibDB.StoreMirror`, read in Dark by
`Darklang.Store.Log`): the ops, commits, branches, name bases and conflict records it touched.
Sync is Dark over that log. An exchange sends the records past the other side's cursor, read as
changes; a first exchange, or a cursor whose record isn't there any more (the mirror was rebuilt),
sends from the start, leaving out the seed's ops, which every store of a build holds. A record
written by applying what a store sent names that store, and goes back to it as nothing.

Applying is one builtin, `syncApply`, in one transaction with the fold, keeping ids, stamps and
commit hashes as they arrived. Every rule only moves a row forward: a branch once merged or archived
stays so, a merge moves a commit only to its parent, a discard takes only a draft (a commit
elsewhere beats it), and a conflict's status only goes to a stronger settlement. So the same changes
twice change nothing, an exchange cut short resumes from its cursors, and a repeated one costs
bytes, not correctness.

A name both stores changed while apart is a conflict. Each store finds it when the other's change
arrives (`Darklang.Sync.Conflicts`), records it under the same id with the same winner (the later
stamp), and keeps both versions. `dark conflicts` shows both; settling one (override, ack) settles
the same record on every store.

Work is named by its person. The hub stamps each op and commit a store pushes with the person its
token names, the first time it hears of it, and every store keeps that (`package_ops.author`,
`commits.author`). Both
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

## Roots

`dark sync add` puts you on a branch of your own, `<you>.root`. What you commit there syncs to
everyone like any commit, and main has it once you run `dark merge <you>.root`. A root stays open
when it merges, on every store, with the branches under it. `dark --branch <name>` starts a branch off
your root, so an agent works there and merges back into the root.

A store that joins with a draft on main stays on main: the root wouldn't show the draft.

The person comes from the token, and is kept as `sync.person`. `Branches.home` is their root. Its id is
worked out from its name, so two machines of one person make the same root while apart. Names that
end in `.root` are kept for roots.

`alice.root.Team.parse` reads `Team.parse` as alice last committed it on her root, in code and in
`view` and `ls` (`Branches.throughRoot`). Code that calls it is pinned to the version it was saved
against. It prints as `Team.parse` once the branch you're on has the same version.

A merge moves a root's ops to main without marking the root merged, so a store that hears of it from
the hub can't tell by the branch. A record that drops ops because of a merge says so in a `moved`
line, and `syncApply` takes them off the root there too.

## Versions

`hello` carries what each side speaks: the sync wire, the format ops are written in, the highest
kind of op it knows (`PackageOp.highestTag`), and the build. Two stores that differ in any of the
first three would misread each other's ops, so the hub refuses
and the store refuses the hub, and the message names the side to update: the older one. Nothing is
lost while they wait, and once both run the same build, sync takes up from its cursors. Builds that
differ only in their commit sync.

`scripts/testing/sync-across-upgrade <dark> <newer-dark>` runs that end to end: a hub
and two people, each with a store of their own, sync; the hub and one person upgrade; the
other is refused and loses nothing, then upgrades and catches up. `scripts/testing/build-newer-cli`
makes the newer dark: this tree with one release step and one op tag more.

## Scenarios

`scripts/testing/sync-scenarios <dark>` runs what a team meets, in the dev container, each
person a home directory under `rundir/` with a store and a dark of its own: two people editing one fn, an edit against a rename or a deprecation, one branch name made on
two stores, drafts against commits, a store offline for a while, a sync killed half way, a hub that
goes silent half way, a hub that restarts, a revoked or wrong token, a machine that restarts, a large change,
secrets and policy, a repeated sync, and a newcomer. Each ends with every store holding the same
committed names at the same hashes. Name scenarios to run only those; `--keep` leaves the
hub and the background syncs running. The stores stay in `rundir/` until the next run.

`scripts/testing/root-scenarios <dark>` does the same for roots: joining, reading each other's roots,
an agent's branch, merges made while someone was away, and a newcomer.

## Backups

Put a store or the hub back with `dark backups restore`: the restored store takes a new
`instance.id`, so the other side meets it as new and both send all they hold. The hub it syncs
through and what the person granted or turned off stay as they are now, not as the backup had them. A file copied over `data.db` keeps the old id, and the other side would trust cursors
from after the copy was taken.

## Where things are

| | |
|---|---|
| `packages/darklang/sync/store.dark` | what changed, read from the mirror; applying (F#: `LibDB/SyncStore.fs`), trusted CLI only |
| `packages/darklang/sync/session.dark` | one exchange, as decisions over records |
| `packages/darklang/sync/conflicts.dark` | which incoming changes conflict |
| `packages/darklang/sync/hub.dark` | the server, tokens, the hub's record of each store |
| `packages/darklang/sync/client.dark` | the store's side: link, HTTP, watcher, status line |
| `packages/darklang/cli/sync.dark` | `dark sync` |

Beside the store, in `~/.darklang/sync/`: `link.json` and `token` on a store that syncs,
`tokens.json` and `peers/` on a hub, `state.json`, `log` and `watch.log` from the watcher. Only a
token's SHA-256 is kept on the hub.
