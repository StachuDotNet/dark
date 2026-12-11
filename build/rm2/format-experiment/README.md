# Store-format experiment (Dec 11)

JSON items vs a binary tree vs items compiled in as data, timed in compiled code. Results:
build/waves/big-plan-dec11/rm2/store-format.md (thinky).

```bash
bash build/rm2/format-experiment/run.sh     # set up, build, compile x64 + armv7, time both, clean up
```

- `tobin.py`: each listed JSON item as a binary tree (`.bin`), and the same items as a Dark
  literal module (`Darklang.Rm2.FormatBenchBaked`).
- `formatBench.dark`: `Darklang.Rm2.FormatBench.main <read|readbytes|json|bin|baked> <dir> <list> <reps>`.
