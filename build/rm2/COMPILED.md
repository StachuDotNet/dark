# The REPL compiled whole (`rm2-compiled`)

`Darklang.Rm2.main` (packages/darklang/rm2/) is `dark` at a terminal as one native binary from
darkc: the kernel's intro and help, then a REPL. A line is parsed by the Dark parser, its names
resolved by the Dark name resolver, and it runs in the interpreter written in Dark, all compiled
in. Stdlib calls inside the interpreter's builtins are darkc's compiled Stdlib.

## Run it

```bash
repl                     # /home/root/dark-rm/compiled-repl/store
repl <store dir>
```

Lines: an expression, `let x = <expr>`, `eval '<expr>'`, `help`, `ext`, `ext show <name>`, `ls`,
`view <name>`, `version`, `quit`, and:

```fsharp
fn Me.Hi.greet '(name: String): String = "hi " + name'
type Me.Demo.User '{ name: String, age: Int64 }'
val Me.Demo.answer '42'
run hello.dark Ada        // its fns, types and vals, then its expressions with `args`
```

Enter on an empty line runs the dim suggestion (the kernel's first steps). Ctrl-D leaves.
`fn`, `type` and `val` lines are kept in `mine.txt` beside the store and replayed at start. A
script's declarations go under `CliScript`, as with `dark run`, and last for the session.

At a terminal the line is edited: left/right, home/end and Ctrl-A/E move, backspace and delete
delete, up/down walk the session's history, Ctrl-C drops the line. Keys go raw only while the
editor reads them, so keys typed while a line runs are echoed by the terminal first; an arrow
then backspace typed that early can come out wrong. Piped input is read a line at a time.

`Darklang.Rm2.batch <store dir> <line>...` runs lines with no intro or prompt (for tests).

## The store folder

Written by `Darklang.Rm2.Bake.main`, read only as far as a line reaches:

| file | holds |
|---|---|
| `meta.json` | well-known types and operators, selfless methods, each trait's method names |
| `extensions.json` | the extensions `help` and `ext` list (read before the store opens) |
| `name/<kind>.<full name>` | that name's hash |
| `loc/<kind>.<hash>` | that item's names |
| `fn/`, `type/`, `value/`, `trait/` `<hash>.json` | the items |
| `impl/<trait hash>.json` | the trait's impls |
| `names.tsv` | every name, for people and grep |

The intro reads `extensions.json` only. Right after it, the store opens and the interpreter is
set up (with Option, Result and the common operators' impls) while the first line is typed. An
impl comes in only when its self type can occur: the common builtin types, any the line names,
custom types once loaded. A run that finds no impl loads that trait's impls whole and runs again.
The bake writes every expression and pattern id as 0 (the interpreter never reads them; parsing
19-digit numbers on the 32-bit device was a large share of reading an item).

On the rM2 (python3 timing): intro and prompt 0.13 s; then, typed after the prompt, `1 + 2`
0.10 s, a first List.map 0.46 s, a first Json.parse 3.7 s. Piped from the start (no typing
time): `1 + 2` 0.83 s, List.map 1.7 s. RSS 38-60 MB.

## Build (on major, in the clone's dev container)

```bash
# 1. the store folder: every Stdlib item and what it reaches (interpreted, reads the SQLite store)
./scripts/run-cli run --allow all Darklang.Rm2.Bake.main /home/dark/.darklang/rm2/store
# 2. the binary: `dark compile` with the rm2-compiled darkc (rundir/rm2c.sh picks the target)
bash build/rm2/compile.sh Darklang.Rm2.main linux-armv7 repl-armv7
# 3. to the device: rundir/rm2/compiled-repl.tar.gz, unpacked into /home/root/dark-rm/compiled-repl
bash build/rm2/stage-compiled.sh && bash build/rm2/deploy-compiled.sh
```

darkc is the `rm2-compiled` branch of the compiler (major:~/code/compiler-rm2-compiled), installed
as rundir/compiler/rm2-darkc behind the pinned commit's `darkc` (a wrapper adding `--target`).
That branch adds `Stdin.readLineOrEnd` and moves its embedded `languageTools/` to this branch's
(`rm2-repin-lite.py <checkout> <dark rev> languageTools/`), so the WrittenTypes the parser makes
match the ones the converter reads.

## What was cut, and what it would take to restore

| cut | why | to restore |
|---|---|---|
| SQLite store, branches, SCM | the store builtins (`pmFind*`, `scmCurrentBranch`, `configGet`) aren't in darkc | a folder baked from the store stands in (`Darklang.Rm2.Store`): read-only, main branch only. Restoring needs darkc externs over SQLite or the store engine in Dark (W777) |
| saving (`fn`, `type`, `val` writes) | no package writes | the lines go to `mine.txt` and are replayed at start. Each definition gets a new hash and what was defined before keeps the old one: redefining `Me.Demo.answer` doesn't change a fn that already used it (the full dark updates dependents). Restoring = the store's package writes |
| `trait`, `impl`, `import`, `commit`, `test`, `search`, `docs`, `config`, `permissions`, `install`… | each needs the store or the CLI's registry | refused with "isn't in this compiled build"; each comes back when its store read does. `run` refuses a file with traits, impls or tests |
| extensions | found in the store by type and run via `applicableByHash` | the bake writes the extension list into extensions.json; `help` and `ext` show them, `ext on` refuses. `on.txt` beside the store says which are on (comma-separated) |
| permissions | the gate reads the store's policy | the interpreter runs with `Gate.allowAll()`: a line may read files, start programs, use the network |
| traces, telemetry, agent | store and HTTP-to-proxy plumbing | left out |
| `Builtin.x` existence check | `Builtin.getBuiltinFn` / `getAllBuiltinValues` aren't in darkc | `NameResolver` resolves any `Builtin.x` name; an unknown one fails when it runs. Restore with a builtin table as data (the interpreter's `Builtins.entries()` names) |
| `Darklang.Rm2.main`, `batch` are trusted compile entries | `dark compile` refuses an entry that reads files ("can't limit that access yet") | `Compiler.Access.trustedEntries`; goes away when compiled code enforces policy |
| value display | `Terminal.renderValue` needs the pretty printer's store reads | `Interpreter.Print.repr` (strings print raw, as the kernel prints them) |
| the kernel's prompt (completion, hints, wrapping) | its view needs the Tui stack | a small editor in `Darklang.Rm2.edit` over `Cli.Prompt`'s editing and history; one row, no wrapping, history not kept between sessions |
