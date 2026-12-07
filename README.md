# MiniDbg (made by claude)

A minimal command-line .NET debugger, gdb-flavoured. Spawns a target console app under
the CLR debugging API, binds source-line breakpoints, and lets you inspect locals.

```
MiniDbg/            the debugger
DebugProjectTest/   the app used to test it
```

## Try it

```bash
dotnet build
./MiniDbg/bin/Debug/net10.0-windows/MiniDbg.exe DebugProjectTest/bin/Debug/net10.0/DebugProjectTest.exe
```

This opens the full-screen view (below). Add `--cli` for the plain line-by-line prompt shown
here. The plain prompt is also used automatically when input is piped in, which is what
scripts and agents do.

The target can be an `.exe` (apphost) or a `.dll` - a bare DLL is not executable, so it is
run through the `dotnet` muxer, which means the pid you see is the muxer's.

```
(minidbg) break Program.cs 17
(minidbg) run
*** breakpoint hit ***
  at Program.cs:17  (token 0x06000002, il offset 8)
(minidbg) locals
  sum = 0
  i = 1
  username = "Developer"
(minidbg) continue
```

### Full-screen mode (the default)

```bash
./MiniDbg/bin/Debug/net10.0-windows/MiniDbg.exe <path-to-exe>
```

Full-screen view with source, locals, call stack, threads and output panes. The command
box at the bottom takes every command below. Source files come from the `.pdb` files next
to the exe, so a program split over several files or projects lists all of them.

`open` (or Ctrl+O) pops up a filter box over the file list. `open shop` opens the one
file matching "shop"; if several match it lists them. The file opens at the top, F9 sets a
breakpoint on its cursor line, and when the program stops in another file the view
follows it. C# files are syntax highlighted.

To watch the GC, run the test app in its `alloc` mode (about 40 seconds of garbage with
periodic gen1/gen2 collections and large arrays), then press F2:

```
minidbg DebugProjectTest/bin/Debug/net10.0/DebugProjectTest.exe --args alloc
```

| key | |
|---|---|
| F5 | run / continue |
| F6 | pause the running target |
| F2 | show or hide the memory / GC panel under the source view, shown by default (also: `memory`) |
| Ctrl+O | open a source file |
| F9 | toggle a breakpoint on the cursor line (arrow keys or click to move it) |
| F10 / F11 / Shift+F11 | next / step / finish |
| Enter on a pane row | print a local, select a frame, switch thread |
| Tab | move between panes |
| Ctrl+Q | quit |

### Threads, memory and GC

`threads` lists every thread in the target, not just the ones the debugging API knows
about: the OS name (`.NET Finalizer`, `.NET Tiered Compilation Worker`, or whatever you
set in `Thread.Name`), the method it runs (the outermost frame in your own code), CPU
time, state, and roughly how much it allocated. Threads that are not managed code (the
runtime's own helpers) show as `native`. The OS-level columns also work while the target
is running; the entry method needs it stopped.

`gc` (and the memory panel) read the runtime's GC events: every collection with its
generation, reason and duration, the heap size per generation as of the last collection,
and where allocations come from by type and by thread. This works with no breakpoints,
so you can launch a program and just watch it. Allocation figures are sampled by the
runtime (about one event per 100 KB), so treat them as proportions, not exact counts.
While the target is paused at a breakpoint the numbers stop moving.

### Commands

| | |
|---|---|
| `file <path>` / `run` | set and launch the target |
| `attach <pid>` | attach to a running .net process |
| `break <file> <line>` | breakpoint; also `break Program.cs:63` |
| `break <Type>.<Method>` | break on entry to a method by name |
| `break ... if <cond>` | conditional: `break Program.cs 63 if i == 3` |
| `tbreak` | one-shot breakpoint, deleted after it fires |
| `delete [id]`, `enable`/`disable <id>` | breakpoint management |
| `continue`, `next`, `step`, `finish` | execution control |
| `interrupt` / Ctrl+C | break into a running target |
| `where` | call stack plus source around the selected frame |
| `bt` | call stack only |
| `listsize <n>` | lines of source shown either side (default 5) |
| `frame <n>`, `up`, `down` | pick which frame to inspect |
| `locals` | locals and arguments of the selected frame |
| `print <expression>` | `print person.Home.City`, `print nums[2]`, `print count * 2 + 1`, `print list.Count - 1`, `print name == "Ada" && age > 30` |
| `set <path> = <value>` | assign to a primitive |
| `catch throw\|unhandled\|off` | exception policy |
| `list [line]`, `threads`, `thread <id or name>`, `gc`, `info`, `input <text>` | |

Flags: `--break Program.cs:63`, `--eval run`, `--attach <pid>`, `--args`,
`--no-color`, `--no-redirect`.
A `.minidbgrc` in the working directory runs before the first prompt.
`MINIDBG_VERBOSE=1` traces callbacks and breakpoint binding.

### Tests

`dotnet test` runs integration tests that drive the real debugger against the real
debuggee over scripted stdin. Line numbers are resolved from `// bp:name` marker comments
in the fixture, so editing it cannot silently invalidate an assertion.

## ICorDebug and Microsoft.Diagnostics.NETCore.Client

Two different channels into the target, used for different jobs.

**ICorDebug**, the unmanaged debugging API, does everything that needs stop-go control:
breakpoints, stepping, stacks, locals. The diagnostics library has no way to pause a
thread, so it cannot do these.

**Microsoft.Diagnostics.NETCore.Client** speaks the diagnostics IPC protocol (EventPipe).
It is read-only and does not stop anything, which is exactly what the GC monitor wants:
`Session/GcMonitor.cs` subscribes to the runtime's GC events with it and parses them with
TraceEvent.

## How it fits together

### 1. Spawning (`Interop/DbgShim.cs`, `Session/DebugSession.Launch`)

`dbgshim.dll` (from the `Microsoft.Diagnostics.DbgShim.win-x64` package) does the launch:

1. `CreateProcessForLaunch(cmdline, suspend: true, ...)` starts the target frozen.
2. `RegisterForRuntimeStartup(pid, callback)` asks to be told when a CLR appears in it.
3. `ResumeProcess(handle)` unfreezes it so the runtime can boot.
4. The callback hands back an `ICorDebug`. On it we call `Initialize()`,
   `SetManagedHandler(ourCallback)`, then **`DebugActiveProcess(pid, ...)`**.

That last call is the one that actually attaches and starts the event stream. Without it
you hold a valid `ICorDebug` that simply never calls you back and the target runs free.

Two things that will silently bite you:

- The startup callback delegate must be stored in a field. It is invoked from native
  code, so if the GC collects it you get a crash or a hang.
- `dbgshim` calls `CreateProcessW` *without* `CREATE_UNICODE_ENVIRONMENT`, so the
  environment block must be **ANSI**, not UTF-16. Passing a UTF-16 block fails with
  `E_INVALIDARG` and nothing tells you why.

### 2. The command loop (`Program.cs`)

Plain `Console.ReadLine` dispatch. The only subtlety is that debugger events arrive on a
runtime-owned thread, not the REPL thread. `run` and `continue` hand control to
`WaitForStop()`, which blocks on a semaphore that the callback releases. `Main` is
`[MTAThread]` so COM does not try to marshal callbacks onto an STA pump.

### 3. Callbacks (`Session/ManagedCallback.cs`)

Every `ICorDebugManagedCallback` event arrives with the debuggee **stopped**. Each
handler must call `Continue()` or the target hangs forever. The one deliberate exception
is `Breakpoint`, where staying stopped is the entire point - it signals the REPL instead.

`ICorDebugManagedCallback` has 26 methods and the vtable order is load-bearing, so the
interface is declared flat with placeholder slots for the ones we ignore.

### 4. Breakpoints (`Symbols/SymbolReader.cs`)

`file:line` is not something ICorDebug understands. Resolving it:

1. On `LoadModule`, read the portable PDB next to the module with
   `System.Reflection.Metadata`.
2. Scan `MethodDebugInformation` sequence points for the first one at or after the
   requested line in that document. That yields a **method token** and an **IL offset**.
3. `module.GetFunctionFromToken(token)` -> `func.GetILCode()` ->
   `code.CreateBreakpoint(ilOffset)` -> `Activate(1)`.

Breakpoints set before `run` stay pending and bind when their module loads.

**One source line is usually several IL offsets.** `for (int i = 1; i <= 3; i++)` emits
the initializer, the increment and the condition all on line 15:

```
il offset   3  ->  line 15     i = 1
il offset  80  ->  line 15     i++
il offset  84  ->  line 15     i <= 3
```

Binding only the lowest offset gets you a breakpoint on the initializer, which runs once
and then never fires again while the loop spins. So `ResolveLineAll` returns every offset
for the line and each gets its own native breakpoint, tracked as one logical breakpoint.

Consecutive sequence points on the same line (80 and 84 above) are one contiguous chunk
of codegen, so those runs are collapsed to their first offset. Without that you stop
twice per iteration. With it you get the initializer plus one stop per iteration, which
is what Visual Studio does.

Also call `module.EnableJITDebugging(trackJitInfo: 1, allowJitOpts: 0)` on load -
without it the JIT optimizes locals away and `locals` mostly shows nothing.

### 5. Stepping (`ICorDebugStepper`)

`step` / `next` / `finish` all go through a stepper created on the stopped thread:

| Command | Call |
|---|---|
| `step` (into) | `StepRange(bStepIn: true, ranges)` |
| `next` (over) | `StepRange(bStepIn: false, ranges)` |
| `finish` (out) | `StepOut()` |

The runtime only knows IL offsets, so a *line* step is a **range** step: look up the IL
ranges the current line covers (`GetLineRanges`), then let the stepper run until
execution leaves them. A line can own several disjoint ranges (a `for` header owns
three), and `StepRange` takes an array for exactly that reason - pass only the chunk
under the IP and `next` lands back on the same line. `SetRangeIL(1)` says the ranges are
in IL, not native, offsets.
`SetUnmappedStopMask(STOP_NONE)` keeps it from surfacing in prologs, epilogs, or code
with no line mapping.

Issue the step, then `Continue()` - the target runs until `StepComplete` fires, which
signals the REPL exactly like a breakpoint does.

Two things that look like bugs but are not:

- `finish` on `Main`'s own frame runs the program to completion. There is no caller to
  return to.
- Right after returning from a call you are back *at the call site*, before the
  assignment lands, so `total` still reads its old value until you `next` once more.

### 6. The call stack (`ICorDebugChain`)

`GetActiveFrame` only sees the leaf, and returns *nothing* when that leaf is native - a
thread parked in `Thread.Sleep` looks frameless. So the walk goes through
`EnumerateChains` -> `EnumerateFrames` per chain, which surfaces the managed frames
sitting underneath the native leaf:

```
   #0  [native frame]
   #1  Thread.Sleep
 * #2  Program.RunHang  at Program.cs:132
   #3  Program.Main     at Program.cs:28
```

This bit interrupt handling twice: first when picking *which thread* to stop on
(selecting by `GetActiveFrame` skipped the one thread the user cared about), then when
picking which frame to land on. After a stop the innermost frame **with source** is
selected, not frame 0.

A method token is only meaningful inside its own module, so symbols are resolved from
the frame's own module. Searching every loaded module for a matching token throws
`Read out of bounds` out of the metadata reader as soon as a framework frame appears.

### 7. Locals and object inspection

At a stop: selected frame -> `ICorDebugILFrame` -> `GetLocalVariable(slot)`. Names come
from two different places, which is easy to get wrong:

- **local** names live in the PDB's `LocalScopes`, filtered to scopes covering the current IP
- **parameter** names live in the assembly's own PE metadata, not the PDB

Iterating the PDB's named slots rather than probing indexes 0..N keeps compiler-generated
temporaries out of the output.

`print` walks fields and array elements via `ICorDebugObjectValue.GetFieldValue` and
`ICorDebugArrayValue.GetElementAtPosition`. Field names come from
`System.Reflection.Metadata` over the module's PE - **which is why there is no
`IMetaDataImport` interop anywhere in this project**. Two traps:

- Inherited fields must be read through the class that *declares* them, not the object's
  own class. `Exception._message` lives several levels up from `DivideByZeroException`,
  so the declaring type is resolved with `GetClassFromToken`.
- `SymbolReader` loads modules that have **no PDB**. Framework assemblies ship without
  one, but their metadata is what gives exception types and their fields names. Without
  it an unhandled exception reports as `object:` with no message.

### 8. Attach and detach

`RegisterForRuntimeStartup` also covers runtimes that have *already* started, so attach
is the same handshake as launch minus the process creation - no
`CreateDebuggingInterfaceFromVersionEx` dance needed.

Two things bite here:

- The module loads for everything already in the process are replayed **asynchronously**.
  Without waiting for that to settle, the first backtrace shows raw method tokens.
- `ICorDebugProcess.Detach` only works from a synchronized (stopped) state. Getting this
  wrong is not harmless: when a debugger exits without detaching, Windows **kills the
  debuggee**. So detach stops the process first, and a process we merely attached to is
  never terminated on exit.

### 9. Exceptions

`ICorDebugManagedCallback2.Exception` carries a `CorDebugExceptionCallbackType`. Default
policy stops only on `Unhandled`. `catch throw` also accepts `FirstChance` - note that
`UserFirstChance`, the one that filters to your own code, only fires when Just-My-Code is
enabled via `ICorDebugModule2.SetJMCStatus`, which this does not do. So `catch throw` is
noisy by design and opt-in.

## The COM interop, and the trap in it

`Interop/CorDebug.cs` hand-declares the ICorDebug subset. Two rules:

**Vtable order is everything.** C# COM interop does not inherit vtable slots, so every
inherited method must be redeclared, in order, before the interface's own methods. That
is why `ICorDebugProcess` restates all ten `ICorDebugController` methods first.

**Check your IIDs against the real header.** Getting these from memory cost real time
here - several were wrong in a way that only shows up as `E_NOINTERFACE` at runtime, long
after the call that "succeeded". The authoritative source is:

```
C:\Program Files (x86)\Windows Kits\NETFXSDK\4.8\Include\um\cordebug.idl
```

For the record, these are adjacent and easy to transpose:

| Interface | IID |
|---|---|
| ICorDebugBreakpoint | `CC7BCAE8-...` |
| ICorDebugFunctionBreakpoint | `CC7BCAE9-...` |
| ICorDebugValue | `CC7BCAF7-...` |
| ICorDebugGenericValue | `CC7BCAF8-...` |
| ICorDebugReferenceValue | `CC7BCAF9-...` |
| ICorDebugHeapValue | `CC7BCAFA-...` |
| ICorDebugStringValue | `CC7BCAFD-...` |
| ICorDebugValueEnum | `CC7BCB0A-...` |

## Agent mode (`--json`)

```bash
MiniDbg.exe --json <path-to-exe> [--break Program.cs:63]
```

A line protocol for scripts and AI agents: one request per line on stdin, exactly one JSON
reply per request on stdout. The first line out is `{"ready":true,"protocol":1,...}`.

A request is a plain command (`next`) or an object: `{"id": 7, "cmd": "print i * 2", "timeoutMs": 5000}`.
Every reply has `ok`, `cmd`, `state` and the `id` if one was sent:

```json
{"id":1,"ok":true,"cmd":"run","text":"*** breakpoint hit ***
  at Program.cs:63 ...",
 "state":{"status":"stopped","selectedFrame":0,
          "stop":{"reason":"breakpoint","file":"...\Program.cs","line":63,"method":"Program.Counter"}}}
{"ok":true,"cmd":"locals","data":[{"name":"sum","value":"0","isArgument":false}, ...],"state":{...}}
{"ok":false,"cmd":"print","error":"no local or argument named nope","state":{...}}
```

- `locals`, `bt`/`where`, `threads`, `print`, `info` and `gc` answer in `data` as structured
  JSON. Every other command answers in `text`, the same words the line prompt prints.
- `state.status` is `idle`, `running`, `stopped` or `exited`. While stopped, `state.stop`
  says why (`breakpoint`, `step`, `interrupt`, `exception`), where, and in which method.
- Anything the program printed arrives in `programOutput` (`stdout` / `stderr`), apart from
  debugger text. Debugger notices such as "breakpoint 1 bound" arrive in `messages`.
- `run`, `continue`, `next`, `step` and `finish` wait for the next stop, up to `timeoutMs`
  (30 s by default). If the program is still going the reply has `"timedOut":true` and
  `"status":"running"`. `wait` waits again, `interrupt` stops it.
- A failed command is `"ok":false` with an `error`; the session carries on. Bad JSON gets an
  error reply too. Closing stdin ends the session.
- Once the program has exited, `state.exitCode` is how it ended.
- `state.stop.file` is only sent when it differs from the previous reply (and always on the
  first stop of a connection), since the full path on every reply is just noise.

### Sessions that outlive a command

Over stdin the debugger dies with the pipe, so an agent that runs one shell command at a time
can not use it. A named session keeps the debugger and the target alive in the background:

```bash
MiniDbg.exe --start bug1 <path-to-exe>     # returns once the session is ready
MiniDbg.exe --send bug1 "break Program.cs:63"
MiniDbg.exe --send bug1 "run"              # prints one JSON reply line
MiniDbg.exe --send bug1 "print i * 2"      # same stopped program, new process
MiniDbg.exe --sessions                     # name, pid, target
MiniDbg.exe --stop bug1                    # ends the session and the target
```

- `--send` exit code: 0 when the reply is `ok`, 1 when it is not, 2 when there is no such
  session. For a long run use `{"cmd":"run","timeoutMs":5000}` and then `wait` / `interrupt`.
- Under the hood `--serve NAME` is the same protocol on a named pipe (`minidbg-NAME`, current
  user only), one client at a time. Names are 1 to 32 letters, digits, `-` or `_`.
- A session nobody talks to for 30 minutes ends itself and kills its target.

### For agents in other repos

`MiniDbg.exe --help` prints the usage plus where the exe, this source and the feedback log
are. `MiniDbg.exe --help agent` is a short guide an agent can follow. To wire up another
repo, add one line to its CLAUDE.md: "to debug .NET, run `<path>\MiniDbg.exe --help agent`".

`MiniDbg.exe --feedback "text"` appends a dated entry (with the folder it was run from) to
`~/.minidbg/feedback.md`; with no text it prints the log. It is append-only. The source path
in `--help` is baked in at build time, so it is the folder the exe was built from.

## Expressions

`print` and breakpoint conditions (`break Program.cs 63 if i > 1 && name == "Ada"`) take
C# expressions over the locals, arguments, closure captures, async locals and fields of
`this`: names, `.field`, `[index]`, literals, `( )`, `!`, unary `-`, `* / %`, `+ -`,
`< > <= >=`, `== !=`, `&&`, `||`. Arithmetic follows C# (integer division truncates,
numbers widen to double, `+` joins strings, `&&` and `||` stop early). `.Length` and
`.Count` work on arrays, strings and the common collections. Enums compare as numbers.

The parser (`Expressions/ExpressionParser.cs`) is hand written and produces a small tree
of records. The evaluator (`ExpressionEvaluator.cs`) only reads that tree, so another
front end, such as one generated from an ANTLR C# grammar, can replace the parser without
touching the evaluator.

## Not implemented

Method and property calls inside expressions (`ICorDebugEval`) - running code in the
target can deadlock it and is a project on its own. Expressions only read values, so nothing
they do can change what the program does. That is also why `list.Count` and `array.Length`
are worked out from the object's fields instead of calling the property.

Edit-and-continue, data watchpoints, mixed-mode native debugging, Windows (non-portable)
PDBs, .NET Framework targets. Linux and the DAP server are planned but not started.

Windows x64 only.
