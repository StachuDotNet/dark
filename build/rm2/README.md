# Dark on the reMarkable 2

Everything lives in `/home/root/dark-rm` on the device. Nothing outside it is touched.

| path | what |
|---|---|
| `bin/dark` | start here: sets `HOME=/home/root/dark-rm/home` and runs `app/dark` |
| `app/dark` | the CLI, NativeAOT for armv7, built from the `rm2` branch (`app/commit`) |
| `lib/` | Debian bookworm's armhf glibc 2.36, libstdc++, OpenSSL 3. `app/dark` loads only these |
| `home/.darklang/` | the store |
| `bin/pty-drive` | runs a command in a sized terminal and types lines into it (for testing over ssh) |

## Try it, in yaft on the Folio

```bash
/home/root/dark-rm/bin/dark
```

The first run unpacks the store (about 45 s). After that a command starts in about 0.3 s.

Bare `dark` is the REPL: type Dark or a command, one line at a time. A new store offers its
first steps on an empty line (enter runs the dim suggestion):

```fsharp
1 + 2
fn Me.Hi.greet '(name: String): String = "hi " + name'
Me.Hi.greet("Ada")
commit -y
ext
```

`ext` lists the extensions; `ext on <name>` turns one on and asks, at the terminal, for what
it needs (`commit` comes with `history`, which asks for package-write). Without the REPL:

```bash
/home/root/dark-rm/bin/dark eval 'Stdlib.List.map([ 1, 2, 3 ], fun x -> x * 2)'
/home/root/dark-rm/bin/dark help
```

## The interpreter written in Dark

```bash
/home/root/dark-rm/bin/dark run --allow all Darklang.Interpreter.Exprs.main '1 + 2' 'Stdlib.List.map([ 1, 2, 3 ], fun x -> x * 2)'
```

Each expression runs through `Darklang.Interpreter` (packages/darklang/interpreter), itself run
by the F# interpreter, and is compared with the F# answer; a difference prints both. Slow on the
device (about 10 s an expression): it loads every item the expression reaches.

## The agent

The agent calls the budget proxy on major (it adds the key; $20 cap tonight), which major
forwards to the device's 127.0.0.1:8742. Once per store:

```bash
/home/root/dark-rm/bin/agent-setup     # placeholder key file, http.loopback on, agent.baseUrl, proxy rule
/home/root/dark-rm/bin/dark ext on ai  # agent, session, sessions, approve; answer y
/home/root/dark-rm/bin/dark agent -p "Write Me.Notes.wordCount that counts words, with a test"
```

The agent runs with what `ext on ai` allowed: the API, native, file-read and package-write.
Commands it runs that come with another extension (`test`, `commit`) need that one on too.
Bare `dark agent` at the terminal is a conversation. `dark sessions` shows what each session
changed, `dark approve` lands it.

## Build and deploy (on major)

```bash
build/rm2/build.sh     # rundir/rm2/dark-rm: NativeAOT publish + bundled glibc
build/rm2/deploy.sh    # to rm2-tunnel:/home/root/dark-rm, keeping home/
```

`build.sh` needs the clone's dev container (it installs clang, lld and llvm in it when missing)
and docker on the host (for bookworm's armhf packages).

## Why the bundled glibc

The device has glibc 2.31. .NET 11's linux-arm runtime needs 2.34, so `build.sh` links against
bookworm's armhf sysroot and ships its loader and libraries in `lib/`. `app/dark`'s ELF
interpreter and rpath point there, so no env var is needed and the system's libraries are not
replaced. It also means the build only runs from `/home/root/dark-rm`.

## Numbers (`eval "1 + 2"`, warm)

| build | time | RSS |
|---|---|---|
| this one (NativeAOT, with onboarding) | 0.28 s | not measured |
| main alone, NativeAOT | 0.28 s | 120 MB |
| main alone, ReadyToRun | 5.1 s | 202 MB |
| the August build (`/home/root/darklang`) | 0.31 s | 121 MB |
