# Using the tools from the command line

`TestStandMCP.exe` also runs without an MCP client: to export sequence files in a CI job, or to call any
tool from a script or a shell. It uses the same code as the server and gives the same answers.

You need TestStand installed and licensed on the machine, in the bitness of the exe (x86 or x64). There is
nothing to register, and nothing keeps running between two commands. The exe is in the `bin` folder of the
release zip; keep that folder together.

## Export sequence files

```powershell
TestStandMCP.exe export C:\Product\Main.seq --out C:\Models\Main.json
```

This writes the same JSON model as the `export_sequence_file` tool. Several files and folders can be given,
and a folder is searched with its subfolders:

```powershell
TestStandMCP.exe export C:\Product\Sequences --out C:\Models --state C:\Models\state.json --tsenv C:\Product\Config\Product.tsenv
```

| Option | Meaning |
|---|---|
| `--out` | The model file when the input is one `.seq`; otherwise a folder, in which the subfolders are kept. Without it, each model is written beside its source as `<file.seq>.model.json` |
| `--state` | A file in which the command remembers what it exported. The next run skips a sequence file that has not changed. A new server version exports everything again |
| `--tsenv` | The TestStand environment to use. Without it, the [configured](../README.md#configuring-it) one applies |

Every file gives one line on stdout, and a file that fails does not stop the others:

```text
exported   C:\Product\Sequences\Main.seq -> C:\Models\Main.seq.model.json (17 sequences, 175 steps, 1.1 s)
unchanged  C:\Product\Sequences\Limits.seq
FAILED     C:\Product\Sequences\Old.seq: Tool execution failed: File format error. ...
1 exported, 1 unchanged, 1 failed
```

| Exit code | Meaning |
|---|---|
| 0 | Every model is written or unchanged |
| 1 | At least one file failed |
| 2 | Nothing was started: a wrong argument, or no connection to TestStand |

- `--state` compares the content of the `.seq`, not its date, so it also works on a fresh checkout. It does
  not notice a changed type palette or environment: leave it out, or delete the file, to export everything.
- A model holds the full path of its source, so models from different checkout folders differ in it.

## Call any tool

```powershell
TestStandMCP.exe --tools "limit"                       # find a tool: every word must occur
TestStandMCP.exe --describe-tool get_numeric_limits    # its arguments, as JSON
TestStandMCP.exe --call get_numeric_limits --args args.json
```

`--args` takes a file with one JSON object, `-` for stdin, or the JSON itself. Prefer a file: Windows
PowerShell 5.1 strips the quotes of inline JSON. Backslashes in paths are doubled, as always in JSON.

The answer goes to stdout, everything else to stderr.

| Exit code | Meaning |
|---|---|
| 0 | The tool answered. Read the answer: it can still hold `warnings` |
| 1 | The tool failed; the answer is the error |
| 2 | Nothing was called: an unknown tool, a missing or unknown argument, or no connection |

### Several calls in one process

Each command starts its own TestStand engine, and what is only in memory is gone when it ends. Repeat
`--call` for calls that belong together. They run in order, up to the first error, and all of them are
checked before the first one runs:

```powershell
TestStandMCP.exe --call enable_step --args step.json --call save_sequence_file --args file.json
```

What this means for single calls:

- Most tools that change a file also save it. `enable_step`, `set_property` and calls with `save:false` do
  not; a note on stderr says so when no `save_sequence_file` follows.
- `async` is always off: the command waits for the result. A shell or CI timeout ends the work midway.
- `start_execution` is refused, because the run would end with the process. `run_sequence` waits and returns
  the results.
- Stepping through a paused execution needs the MCP server.

Do not change a file here while an MCP server or the Sequence Editor has it open. Neither sees the other's
change, and the last save wins.

### A complete example

[cli-example.ps1](examples/cli-example.ps1) builds a small sequence file, runs it with Single Pass, exports it and
rebuilds it from the model. It works the same with the 32-bit and the 64-bit server:

```powershell
powershell -ExecutionPolicy Bypass -File docs\examples\cli-example.ps1 -Exe <TestStandMCP.exe> -OutDir <folder>
```

Check `result` in the answer of `run_sequence`, not only the exit code: a failed test, or a run stopped by a run-time
error (`Paused`), is still an answer, so the exit code is 0. A run that is still open is aborted when the command ends.

## For an agent without MCP

Add this to the instructions file your agent reads, with your own path:

```markdown
Run TestStand tools from the shell with "C:\Tools\teststand-mcp\bin\TestStandMCP.exe":
- Before any TestStand work, run it with --brief and follow those rules.
- Find a tool with --tools "<words>" and read its arguments with --describe-tool <tool>; never guess them.
- Run it with --call <tool> --args <file.json>. Write the arguments file with your file tool.
- Use a shell timeout of 10 minutes.
```

**Do not allow-list `--call`.** Every tool is the same command, so allowing it also allows the tools that
overwrite files and run sequences. And where MCP servers are blocked by policy, ask whoever made the policy
whether this is allowed: it can do nearly everything the server can.
