# ARM7: return to a mid-function label is never claimed (`jumped to 0x...`)

Working on Metal Max 3 (JP, Chinese-patched), recompiling the ARM7 with
`NDSRecomp` + `NDSModernRuntime` (both from `Documents/重装机兵3优化/tool`, plus a local copy of
the tool patched to expand the compressed ARM9 header — separate issue).

The ARM7 boots now (heap table matches the emulator slot-for-slot), but it stops on:

```
System.InvalidOperationException: The game jumped to 0x037FF3BA, which is not a recompiled
function or anywhere a call returns to.
   at LibRecomp.Functions.ThrowIfUnwinding()
   at LibRecomp.Functions.RunFrom(...)
```

## What the code is

`FUN_037FF38C` (Thumb) is a one-shot guarded init:

```
037FF38C  push {r1-r5,lr}
037FF390  ldr  r0, [pc, #0x2c]
037FF392  ldr  r1, [r0]
037FF394  cmp  r1, #0
037FF396  bne  0x037FF3BA          ; already initialised -> epilogue
...
037FF3B0  bl   0x037FF3D0
037FF3B4  adds r0, r4, #0
037FF3B6  bl   0x037FF3DC          ; veneer: bx pc; ldr pc,[pc,#-4] -> 0x037FC930
037FF3BA  pop  {r1-r5}             ; <- branch target *and* the address that gets "returned to"
037FF3BC  pop  {r3}
037FF3BE  bx   r3
```

`0x037FF3DC` is a 2-instruction veneer whose literal points at `0x037FC930` (a normal ARM
function, present in the xMAP).

## What the runtime does

* `IndirectJump(ctx, target)`: if the target is a function it **calls** it; otherwise it sets the
  single unwinding slot (`IsUnwinding = true; _unwindTarget = target & ~1`).
* Every frame checks `if (Recomp.IsUnwinding && !Recomp.TryResumeAt(<its return address>)) return;`.

With `MM3_UNWINDLOG=1` the trace ends like this:

```
UNWIND push 0x037FC680 / try 0x037FC680
VENEER    lr=037FF3BB sp=0380F934     <- veneer entered, note lr = 0x037FF3BB
TARGET930 lr=037FF3BB sp=0380F934
UNWIND push 0x037FDE70 / try 0x037FDE70
UNWIND push 0x037FF3BA                <- never claimed
```

So the return value `0x037FF3BB` (i.e. `0x037FF3BA` with the Thumb bit) is unwound, but no frame
calls `TryResumeAt(0x037FF3BA)` — because `0x037FF3BA` is a **label inside the still-active
function**, not a call site.

## Things already ruled out (with evidence)

| hypothesis | evidence against |
| --- | --- |
| missing symbol at the target | the target is a label inside `FUN_037FF38C`, not a function start |
| splitting the epilogue into its own function | it then pops the wrong frame (`pop {r3}`/`bx r3` uses the parent's stack) |
| Thumb bit mismatch (`0x...BB` vs `0x...BA`) | normalising both sides in `TryResumeAt`/`TailJump` does not change the outcome |
| caller's claim line skipped | no `try` is ever logged for that address |
| IRQ clobbering callee-saved registers | identical behaviour with IRQ delivery disabled |
| indirect call (`blx`) not setting `ctx.R14` | patched the generator so `IndirectCall` sets a return address and continues; this path still fails |
| skipping the init | next failure is a stack address (`0x03803B46`), i.e. the init is required |

## What would fix it (suggestions)

1. **Per-frame return stack instead of the single slot**, plus a way to resume at a
   mid-function label: the generator already knows every label (`L_XXXXXXXX`); if each function
   started with a small dispatch, e.g.
   ```csharp
   if (Recomp.TryTakePendingResume(0x037FF3BAu)) goto L_037FF3BA;
   ```
   an unwind whose target is a label could be resumed in the *owning* function.
2. Or: model mid-function labels that are also return targets as real functions with explicit
   entry state (only the epilogue - what I tried - is not enough, because `pop {r3}` depends on
   the parent's frame).

## Extra data, if useful

* xMAP for the ARM7: 1718 functions, 0 problems; ~220 `extra_funcs` were needed because many
  function pointers live in module data that the symbols do not name (I can share the generator
  patch that finds them: scan module bytes for words pointing into module code that no symbol
  covers, keep those whose target starts with `push`/`stmdb`).
* The ARM7 relocates itself through its own autoload table (`0x037F8000` and `0x027E0000`);
  `NDSModernRuntime` has no autoload handling, the game's boot stub does the copy — that part
  works fine.

---

## Update after further experiments

### The decisive measurement

`LibRecomp/Functions.cs` was instrumented so both `IndirectJump` (which records an unwind target)
and `TryResumeAt` (which lets a frame claim one) print unconditionally. The tail of a run:

```
PUSH 0x037F8358 / TRY 0x037F8358
PUSH 0x037F838C / TRY 0x037F838C
PUSH 0x037FC680 / TRY 0x037FC680
PUSH 0x037FDE70 / TRY 0x037FDE70
PUSH 0x037FF3BA                <- no TRY ever follows
GAME ERROR: jumped to 0x037FF3BA
```

Every other return is pushed *and* claimed one frame up. For `0x037FF3BA` no frame claims it, and
the exception surfaces from `Functions.RunFrom` (thread level), i.e. the whole chain returned to
the thread entry with the unwind slot still set.

### Why

The path from the thread entry down to the veneer is built from **tail jumps**
(`IndirectJump` + `TailJump`). A tail jump deliberately creates no frame, so the function that
semantically owns `0x037FF3BA` (the parent whose epilogue label it is) is not on the C# stack and
never gets a chance to claim the return. The single unwinding slot cannot represent "this return
belongs to a frame that a tail jump replaced".

### Experiments that did not fix it (all reverted)

| change | result |
| --- | --- |
| `EmitUnwindCheck(null)` no longer throws (leave the unwind to the caller) | same failure, still thrown at thread level |
| generator: `IndirectCall` sets `ctx.R14` and continues after the call | same failure |
| generated veneer calls its literal target directly (skip `IndirectJump`/`TailJump`) | same failure — the return does not come from that veneer path |
| splitting the epilogue label into its own function | pops the wrong frame (`pop {r3}; bx r3` needs the parent's stack) |
| skipping the guarded init entirely | next failure is a stack address (`0x03803B46`) — the init is required |

### What would fix it

A per-frame return stack in the runtime: every transfer that carries a `link` pushes
`{link, returnAddress}` instead of replacing a frame, and `bx lr` / `pop {pc}` pops and compares
against it. That keeps the existing `TryResumeAt` checks working for tail-jumped code, and makes a
return to a mid-function label resolvable, because the owning activation's state is still recorded.

(Label-resume via a `label -> function` map plus an entry dispatch was also considered; it is a
special case of the same idea and, without the saved activation, re-entering an epilogue pops
garbage — verified.)
