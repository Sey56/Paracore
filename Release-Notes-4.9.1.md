# Paracore v4.9.1 — technical release notes

**Windows x64 · one .NET 8 payload · Revit 2025, 2026 & 2027**

A patch release. It closes four silence bugs found after 4.9.0 shipped: a bulk delete that could
report success while deleting nothing, an image export that could silently pick the wrong view,
an annotation-hiding pass that could return a "clean" picture with dimensions still in it, and a
chart call to an MCP client that returned no numbers. It also reworks the desktop welcome gate so
its three feature cards actually open the help guides they describe.

> **Supersedes the published v4.9.0.** Everything in
> [v4.9.0](Release-Notes-4.9.0.md) is included, including Dynamo export, local Roslyn IntelliSense
> and the Analytics-table refresh. This note covers the 4.9.0 tree plus the changes listed in §2–§4.

> **This is an update, not a breaking change.** No public API was removed and no signature was
> taken away. Scripts that were already correct keep working. The changes turn quiet wrong answers
> into either the right answer or a clear error.

## 0. Product split — read this first

This release page carries four installers belonging to **two independent version lines**. They
are collected here so non-programmers have one download location, not because they share a version
number.

| product | version | installers | where its changes are documented |
|---|---|---|---|
| **Part A — Paracore** — engine, Revit add-in, desktop app and VS Code extension | `4.9.1` | `Paracore_4.9.1_x64.msi`, `Paracore_Addin_v4.9.1.exe`, `corescript-4.9.1.vsix` | §2, §3, §5 |
| **Part B — Paracore-Gen** — the MCP server, its wire client and the shared `mcp_core` library | `2.1.4` | `Paracore-Gen-v2.1.4.exe` | §4 |

**Part A — Paracore 4.9.1** covers the engine, add-in and desktop app.
**Part B — Paracore-Gen 2.1.4** covers the MCP server and shared core. Sandboxing, the consent
gate, the read-only guard and the summariser are Part B concerns, not add-in features.

The **VS Code extension is repackaged at 4.9.1 with no code change** — its last functional change
was in 4.8.4. Its source is unchanged in this patch; it is listed in §1 only so all four assets are
available at the same version on this page.

---

## 1. Download — one page, four installers

| Installer | What it installs | Version |
|---|---|---|
| `Paracore_4.9.1_x64.msi` | Paracore desktop app | 4.9.1 |
| `Paracore_Addin_v4.9.1.exe` | Revit add-in (2025 / 2026 / 2027) | 4.9.1 |
| `corescript-4.9.1.vsix` | VS Code extension — unchanged since 4.8.4 | 4.9.1 |
| `Paracore-Gen-v2.1.4.exe` | Paracore-Gen MCP server | 2.1.4 |

The **desktop app** and **Revit add-in** are the two Paracore components — install both. The VS Code
extension and Paracore-Gen are optional. Paracore-Gen's own tag carries a pointer release with no
assets, so this page remains the single place to download all four.

⚠ Installer filenames follow the 4.8.4 convention; confirm them against the actual build output
before publishing.

---

## 2. Engine — four silent failures made loud

### 2.1 `.Delete()` no longer reports success when it deleted nothing

`CoreScript.Engine/Globals/CollectionUIExtensions.cs`. The bulk delete loop caught every
exception with an empty `catch { }` and counted nothing. A delete that failed for **every**
element — text notes did exactly that — committed an unchanged transaction and read as success.
Pinned elements were skipped without a word.

The loop now counts `deleted`, `skipped` and `pinned`, and records up to five failure reasons:

- if nothing was deleted **and** there were real failures, it throws
  `Delete failed for all N element(s): …` with the reasons;
- if there were partial failures, it prints `Delete: N deleted, failures: …`;
- if everything was skipped, it prints `Delete: nothing deleted — all N element(s) were skipped
  (N pinned). Pinned elements are not deleted; unpin them first (e.Pinned = false inside
  Transact, then .Delete()).`

Pinned skips are counted as *skipped*, not *failures* — a pinned element is a deliberate guard,
not an error. Verified live: a three-element all-pinned collection was skipped with the exact
message above, and all three element ids still existed afterwards (§5.2).

### 2.2 `ExportImage` resolves a view name properly and refuses an ambiguous one

`CoreScript.Engine/Globals/ScriptApi.ViewExport.cs`. A view name is **not unique** in Revit. The
test model has three views named `02 - Ground Floor Plan` (FloorPlan, CeilingPlan, EngineeringPlan).
The old resolver used `FirstOrDefault` on a bare-name match and silently exported whichever one
came first.

Resolution now:

1. matches the full `"Name (ViewType)"` form first, case-insensitively;
2. falls back to the bare name;
3. refuses more than one match, naming every candidate:
   `ExportImage: 3 views are named '…'. Pass the name with its type to choose one: '… (FloorPlan)', '… (CeilingPlan)', '… (EngineeringPlan)'.`

The "no such view" hint now tells the caller to use `'Name (ViewType)'` when a name repeats.
Verified live on the installed build (§5.2).

### 2.3 A template-locked view no longer yields a "clean" export with annotation still showing

`ScriptApi.ViewExport.cs`, `HideAnnotationCategories`. Measured live: on a view **with** a view
template, `SetCategoryHidden` does not silently ignore the request — it **throws**
`"Category cannot be hidden"` for every annotation category. Counting only a read-back mismatch
missed the entire failure and returned a clean-looking image with grids, dimensions and tags still
in it.

`HideAnnotationCategories` now takes an `out int lockedCategories` and counts every template
refusal. `ExportImage` prints a warning when that count is non-zero:

> `WARNING: N annotation categories stay visible on view '…' — its view template locks visibility, so the picture may still show dimensions, tags or markers.`

The picture is still returned — the view is left exactly as the user had it — but the caveat now
travels with it. A category that is genuinely hidden by the view is not counted; on the same test
model the warning reported **220** categories in `tags` mode and **225** in `model` mode, while a
view with no template exported with **no warning** (§5.2).

### 2.4 Two stale file-guard refusal messages corrected

`CoreScript.Engine` REPL file guard. Two refusal strings still described the old all-or-nothing
file policy after allowlisted file access landed. The behaviour was already current; the messages
now match it. No script needs changing.

---

## 3. Desktop app — the welcome gate is usable and fits the screen

`rap-web/src/features/auth/components/WelcomeGate.tsx`, `AppLayout.tsx`, `globals.css`.

- **The three feature cards are real buttons.** They previously looked clickable but did nothing.
  They now open the relevant help guide in the browser: **Interactive C# REPL Console → REPL
  lessons**, **Gallery Scripts → Gallery lessons**, **BIM Watchdog Sentinels → Sentinels guide**.
  Reordered to **REPL → Gallery scripts → Sentinels**.
- **The hero text is short and accurate.** It now says only that you can explore Revit with a live
  C# REPL and turn what works into Gallery scripts with editable parameters. The
  "Robust watchdog…" sentence is gone.
- **The false "Engine ready" pulse is removed.** Execution capability was never a property of the
  desktop app — it depends on Revit being open and the Paracore server being toggled on. The
  status line now reads **"Live REPL · Gallery scripts"**, which describes the app, not a runtime
  state it cannot know.
- **The overlay is opaque.** It used to be translucent (`bg-white/95`), so the Run button and the
  workspace showed through behind it. It is now a full-bleed flex surface with no underlying UI
  visible.
- **Fits a default 800×600 window.** The gate is height-aware with compact rules; its bottom edge
  is visible instead of being pushed off-screen.
- An invalid icon alias (`faShieldCheck`) was replaced with `faShieldHeart`, and a bare `catch
  (err: any)` was typed.

These are presentation changes only. No engine, add-in or wire contract changed.

---

## 4. Paracore-Gen 2.1.4 — what the MCP client actually receives

`paracore-mcp-core` and `paracore-gen`.

### 4.1 Charts return their data

`mcp_core/summarizer.py`. A `BarGraph` / `PieGraph` / `LineGraph` call used to return
"Chart rendered — check the Analytics tab." An MCP client has no Analytics tab, so it received no
numbers at all. The summariser now turns the grouped rows into a compact markdown table with the
same 50-row cap, head/tail display and totals line as `.Table()`, and labels it
`**Bar chart**` / `**Pie chart**` / `**Line chart**`. Verified live for all three (§5.2).

### 4.2 `export_view` uses one resolver and passes the canonical name

`mcp_core/tools.py`, `paracore-mcp-core/mcp_core/server.py`. The MCP side now uses the *same*
resolve-then-disambiguate algorithm as the engine: full `"Name (ViewType)"` first, bare name
second, refuse an ambiguous bare name with the candidate list. The resolved view is re-passed to
`ExportImage` as `__v.Name + " (" + __v.ViewType + ")"` — the old code passed the bare name, so a
disambiguated request could still fail inside `ExportImage`'s own resolver.

The tool now also forwards the engine's annotation-lock warning beside the returned image rather
than dropping it. The doc example was corrected from `(Floor Plan)` to the real Revit value
`(FloorPlan)`. Regressions pinning all of this are in `paracore-gen/tests/test_export_prune.py`.

### 4.3 Reflection boundaries are stated up front

`mcp_core/server.py` `COMMON_RULES`. An agent could previously spend several calls discovering that
`GetType().Name`, `Type.GetType`, `Activator`, `.Assembly`, `GetMethod(s)`, `GetProperty/Field/Member`,
`BindingFlags`, `MethodInfo`, `InvokeMember`, `dynamic` and `System.Reflection` are all refused by
the sandbox. The guidance now names those patterns before code is written and gives the supported
alternatives: typed checks (`x is Wall`), `GetTypeStr/Num/Val/Int`, `NativeProperties()`,
`ReflectionProperties()`, `GetElementType()` and `ex.Message`. The refusal itself is a hard engine
boundary, not a style rule — a live probe was refused with the actionable explanation (§5.2).

### 4.4 Shared skills and docs

`display-visualize`, `aggregate-group`, `parameter-access` and `materials-units` skills were
updated for the chart-data behaviour and the correct `Group | Count | Total` row shape. A
`ROADMAP.md` was added to the shared core recording post-patch work (MCP Tasks, elicitation, MCP
Apps / structured content, tool annotations and capability gaps). It is planning material and does
not change this release's behaviour.

---

## 5. Verification

### 5.1 Which artifact was tested

Per the rule that a green gate against a build directory answers "did I compile the right code?",
not "is the right code running?", identity was checked by hash and process start time:

| artifact | installed | matches | hash |
|---|---|---|---|
| `paracore-gen.exe` | `AppData\Roaming\paracore-data\mcp-servers\`, 2026-12-15 08:48:00 | source `dist/`, 08:48:01 | `2b47da64…f85b2d` |
| `CoreScript.Engine.dll` (Revit add-in) | `ProgramData\Autodesk\Revit\Addins\2025\Paracore\`, 08:46:08 | Release build output, 08:46:08 | `06967108…186ed` |

Revit started at **09:07:50**, after the DLL was installed at 08:46:08, so the running Revit had
the new DLL loaded. Both source fix files predate their builds. These checks were made before the
4.9.1 / 2.1.4 version bump; the bump changes version surfaces, not code, so the behaviour verified
here is the behaviour that will be rebuilt and released.

### 5.2 Live results — on the installed build, Revit 2025, `ForTesting.rvt`

| check | result |
|---|---|
| connection | `ping` connected; `get_context`: 198 walls, 48 rooms, 9 levels |
| ambiguous view name | `export_view("02 - Ground Floor Plan")` refused, listing all 3 candidates with types |
| canonical view name | `export_view("02 - Ground Floor Plan (FloorPlan)", "tags")` exported; warning: **220** categories locked |
| same view, `model` mode | warning: **225** categories locked |
| no-template view | `01 - Basement Floor Plan (FloorPlan)` exported with **no** warning |
| active-view path | `export_view()` (no name) exported successfully |
| pinned delete | 3 all-pinned elements: "nothing deleted — all 3 were skipped (3 pinned)"; all 3 ids still exist |
| plain write | `Comments` `'' → 'PC-LIVE-TEST' → ''`, restored; no residue |
| success delete | temp model line created then deleted, net zero; at-origin lines 0, walls 198, rooms 48 unchanged |
| charts | Bar `Count 48, Total 792.66…`; Pie `Count 39`; Line `Count 198, Total 709.86…` — all with rows and totals |
| reflection guard | `GetType().Name` refused with the typed-check alternative |
| extension wire format, single file | `source=VSCode`, `parameters_json="[]"`, one `.cs` → `is_success=true`, `VSCODE-WIRE-OK walls=198` |
| extension wire format, multi file | same request with two `.cs` files → `is_success=true`, `MULTI-WIRE-OK walls=198` |

The extension's gRPC surface was checked against the desktop app's because both talk to the same
Revit engine but keep separate clients. The proto files are **byte-identical**
(`5468d757…e211d0`), the extension loads it dynamically at runtime (so there are no stale static
stubs to drift), both target `localhost:50051` over HTTP/2, and the generated Python stubs in all
three shipped locations are byte-identical (`5cb293e3…b71ea`) and carry the current fields. The
two live wire calls above exercise the exact request shape the extension sends.

### 5.3 Regression gate

| suite | result |
|---|---|
| `paracore-gen` pytest | **196 passed** |
| `paracore-model` pytest | **59 passed** |
| `paracore-family` pytest | **59 passed** |
| `paracore-forge` `tests/smoke_offline.py` | **199 passed, 0 failed** |
| `git diff --check` (all six repos) | clean — only LF→CRLF informational warnings |

**Not verified in this patch:** Revit 2026/2027 (only 2025 was live), the installers themselves,
and the VS Code extension's UI end-to-end — its two wire calls were driven directly over gRPC, not
through VS Code.

---

## 6. Versioning

`paracore` versions as **one unit**: engine, Revit add-in, desktop app and VS Code extension all
carry `4.9.1`. `scripts/Set-Version.ps1` is the only writer of the stored surfaces; the build
scripts read `VERSION` before building.

`paracore-gen` versions independently from its own root `VERSION` via its own `Set-Version.ps1`
(`VERSION`, `pyproject.toml`, `uv.lock`) — this release is `2.1.4`. `paracore-mcp-core` is a
library with no version number; its identity is the `CORE_VERSION` short SHA baked into the exe.

---

## 7. Release readiness — READY

All four assets are collected on this page. The engine, desktop app and MCP server fixes are
verified live on the installed build; the extension is repackaged with no code change. No known
defect blocks the patch release. Post-patch enhancements are recorded in
`paracore-mcp-core/ROADMAP.md` and are explicitly **not** part of this release.
