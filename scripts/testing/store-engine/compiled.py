#!/usr/bin/env python3
# compiled.py <repo> <out.dark> <main.dark> [--no-check]: the store engine and what it uses as one
# file for `darkc FILE`, with shims for the dark Stdlib names darkc's stdlib lacks. <main.dark>
# holds `main(): Int64` (bench-compiled.dark, import-compiled.dark). `dark compile` refuses fns
# that touch files, so this is how the engine is measured compiled.
#
# --no-check: records are not verified on read (darkc's SHA-256 is ~2.7 s/MB), to see the
# engine's own cost.
import sys

repo, out, main = sys.argv[1], sys.argv[2], sys.argv[3]


def body(path):
    text = open(f"{repo}/{path}").read()
    lines = text.split("\n")
    i = next(n for n, l in enumerate(lines) if l.startswith("module "))
    return "\n".join(lines[i + 1:])


def indent(text, n):
    return "\n".join((" " * n + l) if l.strip() else l for l in text.split("\n"))


shims = '''
module Stdlib =
  module Binary =
__BINARY__

  module Base16 =
    let encode(b: Bytes): String = Stdlib.String.toUppercase(Stdlib.Blob.toHex(b))
    let decode(s: String): Stdlib.Result.Result<Bytes, String> = Stdlib.Blob.fromHex(s)

  module UInt8 =
    let toInt64(x: UInt8): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromUInt8(x)))
  module Int8 =
    let toInt64(x: Int8): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromInt8(x)))
  module UInt16 =
    let toInt64(x: UInt16): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromUInt16(x)))
  module Int16 =
    let toInt64(x: Int16): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromInt16(x)))
  module UInt32 =
    let toInt64(x: UInt32): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromUInt32(x)))
  module Int32 =
    let toInt64(x: Int32): Int64 = Builtin.unwrap(Stdlib.Int.toInt64(Stdlib.Int.fromInt32(x)))
  module UInt64 =
    let toInt64(x: UInt64): Stdlib.Option.Option<Int64> = Stdlib.Int.toInt64(Stdlib.Int.fromUInt64(x))
    let toBigInt(x: UInt64): BigInt = Stdlib.Int.fromUInt64(x)

module SCM =
  module Branch =
    val mainBranchId = Stdlib.Uuid.parse("00000000-0000-0000-0000-000000000001") |> Stdlib.Result.withDefault(Stdlib.Uuid.generate())

module LanguageTools =
  type ID = Int64
  type TLID = UInt64
  type Sign =
    | Positive
    | Negative

  module ProgramTypes =
__PT__

  module BinarySerialization =
__BS__

  module Dependencies =
__DEPS__

module Store =
  module Engine =
__ENGINE__

  module Main =
__MAIN__

Darklang.Store.Main.main()
'''
src = shims
src = src.replace("__BINARY__", indent(body("packages/darklang/stdlib/binary.dark"), 4))
src = src.replace("__PT__", indent(body("packages/darklang/languageTools/programTypes.dark"), 4))
src = src.replace("__BS__", indent(body("packages/darklang/languageTools/binarySerialization.dark"), 4))
src = src.replace("__DEPS__", indent(body("packages/darklang/languageTools/dependencies.dark"), 4))
src = src.replace("__ENGINE__", indent(body("packages/darklang/store/engine.dark"), 4))
src = src.replace("__MAIN__", indent(open(main).read(), 4))
if "--no-check" in sys.argv:
    src = src.replace("checkOf(previous, body) == check", "true")
open(out, "w").write("module Darklang\n" + src)
