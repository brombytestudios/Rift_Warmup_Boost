# Rift Warmup Boost

> **Unofficial sub mod** by Valheim_Senfdeckel. It is not part of Beyond and is not made, supported or endorsed by Brom8 or by the authors of the other mods it works with.

Client plugin that shortens Beyond's "Rift world warm-up" after you join a world.

## Features

- After each world load Beyond prepares a rift world kit on the main thread, at 1.5 ms per frame. This plugin raises that per-frame budget (default 8 ms) while you are in the world.
- Inside the loading screen Beyond's own 1.5 ms stays, so loading of the surroundings is not slowed down.
- It does not raise the budget while you teleport.
- If a call reaches Beyond's step limit and budget is left, it calls again (at most 16 calls per frame). Beyond keeps its own bookkeeping.
- Order and content of the work do not change, only the number of steps per frame. A higher budget means fewer frames per second while the warm-up runs.
- If Beyond's classes are not found (different version), it logs this once and does nothing.

## Requirements

- Valheim with BepInEx.
- Beyond by Brom8 (soft dependency; written against 0.131.19).

Unofficial add-on, not affiliated with or endorsed by Brom8. It ships no Beyond code and hooks into Beyond at runtime.

## Installation

Put the DLL into `BepInEx/plugins/Rift_Warmup_Boost/`.

Client only.

## Configuration

`BepInEx/config/senfdeckel.riftwarmupboost.cfg`:

| Section | Setting | Default | Meaning |
|---|---|---|---|
| 1 - General | Enabled | true | Off = Beyond's own 1.5 ms per frame |
| 1 - General | BudgetMs | 8 | Milliseconds per frame for the warm-up (1.5 to 20) |
| 2 - Log | ProgressEverySeconds | 15 | Log the warm-up progress every N seconds (0 = only the summary) |

## Building

C# 5, compiled with `csc` from .NET Framework 4 via `Build-RiftWarmupBoost.ps1`. The script expects a local Valheim dedicated server with BepInEx next to the Tools folder; adjust the paths to build elsewhere.

## License

All rights reserved. The source is published for reading and reference; no permission is granted to copy, modify or redistribute it.
