# Paracore v4.9.1 — technical release notes

**Windows x64 · one .NET 8 payload · Revit 2025, 2026 & 2027**

A patch release for **Paracore** (engine, Revit add-in and desktop app), published together with an
update to **Paracore-Gen** (the MCP server). The bulk of this patch is in Paracore itself: parameter
reads that lied, diagnostics that pointed at the wrong line, one engine behaviour split into two,
Dynamo export that needed Revit when it did not, and a desktop app that copied the wrong table
rows. A smaller set of fixes lands in the MCP server: charts that carried no numbers, an ambiguous
view name, and reflection boundaries stated up front.

> **Supersedes the published v4.9.0** (`22ffabc4`). Everything in
> [v4.9.0](Release-Notes-4.9.0.md) is included, including Dynamo export, local Roslyn IntelliSense
> and the Analytics-table refresh. This note covers the **35 functional commits** from
> `22ffabc4` to `4dd36323`, plus the three in-tree fixes shipped in the release commit
> `0dd08ee4` (§2.5). §7 is the complete inventory.

> **This is an update, not a breaking change.** No public API was removed and no signature was
> taken away. Scripts that were already correct keep working. Most changes turn quiet wrong
> answers into either the right answer or a clear, actionable error.

## 0. Product split — read this first

Four installers are collected on this page so non-programmers have one download location. They
belong to two independent version lines, plus a shared library:

| product | version | installers | where its changes are documented |
|---|---|---|---|
| **Part A — Paracore** — engine, Revit add-in, desktop app and VS Code extension | `4.9.1` | `Paracore_4.9.1_x64.msi`, `Paracore_Addin_v4.9.1.exe`, `corescript-4.9.1.vsix` | §2–§4, §7.1, §8 |
| **Part B — Paracore-Gen** — the MCP server, its wire client and shared `mcp_core` library | `2.1.4` | `Paracore-Gen-v2.1.4.exe` | §5, §7.2, §7.3 |

`paracore-mcp-core` is a public library with no version number; its identity is the `CORE_VERSION`
short SHA baked into the exe. It is tagged `release-4.9.1` here. Sandboxing, the consent gate, the
read-only guard and the summariser are Part B concerns, not add-in features.

The **VS Code extension is repackaged at 4.9.1 with no code change** — its last functional change
was in 4.8.4. It appears in §1 only so all four assets are available at matching versions.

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
assets, so this page stays the single place to download all four.

⚠ Installer filenames follow the 4.8.4 convention; confirm them against the actual build output
before publishing.

---

## 2. Engine — accurate answers, honest output

### 2.1 Parameter reads stop inventing values

- **`GetNum` rejects non-numeric storage** (`0c440408`). The concrete case was a Wall's
  "Base Constraint" (an ElementId parameter): Revit's `AsDouble()` answers `0` for ElementId and
  String parameters, so it read as a real numeric zero with no name guard firing — a plausible
  lie. `GetNum` now refuses at the point of reading and names the correct accessor (`GetStr`).
  Numeric storage (Double and Integer, including the Yes/No checkbox) stays allowed, and pack
  code keeps the released contract so a numeric name probe still gets its harmless `0` on a miss.
- **A filter value that names no element is flagged** (`4c2033f4`, `c50621a6`). When `WhereParam`
  exact-string equality is applied to an ElementId parameter (or the Level alias) and returns zero,
  the value is checked against the document catalogue. A value that cannot exist anywhere raises
  one line naming the parameter and telling the user to check the real values in the model (it
  does not list them — that would turn the error into another filter); a real value with no
  matching element still returns zero. Measured live:
  `"Ground Level"` is a real Level with no walls (must stay `0`); `"Level 1"` is not a Level (must
  raise). Free text, numeric and contains/starts operators are untouched.
- **`CombinedParams()` now respects the scope of the element you asked for** (`df3f456d`).
  Previously it emitted *both* Instance and Type rows for every element, which made no sense: on
  an ElementType every row was duplicated (because `GetElementType()` returns the element itself),
  and on a Floor instance it placed the instance `Thickness` beside the type's `Default Thickness`
  as though both described the same element. Now the collection you write decides the scope:
  `GetElements<Floor>().First().CombinedParams().Table()` lists Native and Instance parameters only
  (a Floor is an instance), while `GetElements<FloorType>().First().CombinedParams().Table()` lists
  Native and Type parameters only (a FloorType is a type) — no instance parameters. Native
  properties are included in both because they are not strictly instance- or type-owned.
  Verified live on Floor 673215 and FloorType 86313.
- **Default `Table()` no longer raises on a Room** (`3bc4c276`). The concrete failure was
  `GetElements("Rooms").Table()`: the old code asked every instance for `GetStr("Family")` and
  `GetStr("Type")`, and a Room declares neither, so it raised. Column names are now resolved from
  the parameters the element actually declares, and `GetStr` is never called for an undeclared one.
  A parameter that exists but holds no value is not a real Family/Type either: Rooms and Views
  declare `Family Name` / `Type Name` as empty strings, which used to leave blank Family/Type
  cells and skip the fallback. Columns are chosen from the first element's real values and
  declared parameters: elements with Family/Type values show `Id | Family | Type | Category`;
  elements without them that declare `Area` (Rooms, Areas) show `Id | Name | Area | Category`
  with the area in the project's area unit (m² in a metric project, ft² in an imperial one);
  any other category without Family/Type (Views, Materials, Reference Planes, Pipe Segments, …)
  keeps `Id | Family | Type | Category` with blank Family/Type cells — a shape that works for
  categories we have never seen, and never asks for a parameter the category does not declare.
  Both table entry points share the one implementation.
- **One native property, not the whole table** (`14260a94`, perf). `GetStr` step 4,
  `_declaresParameter` and `_canResolveName` built all twelve `NativeProperties()` rows to read one
  name — including two central-model round trips. A name no element declared cost ~0.5 s, so
  `Doc.GetBOQValidationReport().Table()` crawled thousands of walls and froze Revit's
  single-threaded UI with no dialog. They now resolve only the name asked for. Table output is
  unchanged.

### 2.2 Units and rounding now agree with Revit

- **`GetNum(name)` with no unit returns the project's display unit.** It used to return Revit's
  internal units, so `GetNum("Area")` gave `47.26` (ft²) while `GetStr("Area")` gave `4.391` (m²)
  for the same metric room — an unlabelled number in a unit the caller never chose. Now an omitted
  unit means the project's own display unit (the one `GetStr`/`GetVal` already use), so all three
  accessors agree. An explicit unit string is still an override (`GetNum("Area","ft2")` →
  `47.2648…`), and the value stays **exact** unless `decimals` is passed. Filters, sums and
  aggregates keep computing in internal feet through a private `GetNumInternal`, so `WhereParam`,
  `SumParam` and `GroupByParam` are unchanged.
- **Tables show the full value and name their unit.** Structured-output tables used to silently
  cut a float to 12 significant digits; they now show the value the accessor returned. The default
  `Area` column is labelled with the project's unit (`Area (m²)` / `Area (ft²)`) instead of a bare
  `Area`, so a number is never ambiguous. The `materials-units` and `parameter-access` skills and
  `EXTENSION_METHODS.md` state the new contract (`decimals = -1` is exact).
- **A projected table names the unit of every column it knows.** A `.Select(...)` that builds a
  row from `GetNum("Area", "m2", 3)` now renders `Area (m²)` in the header; a project-unit
  `GetNum("Area")` renders the project's unit. The unit the accessor converted to travels with the
  value (`UnitValue`/`UnitText` — structs that still convert implicitly to `double`/`string`, so
  existing arithmetic is unchanged). Cells stay bare numbers, so the column remains summable and
  comparable — the unit lives in the header only, and a `UnitValue`/`UnitText` cell serializes as
  the number or the text itself (never `{"Value": …, "Unit": …}`). `SumParam` and
  `GroupByParam(...).Total` carry their unit the same way.
- **`GetElements("Rooms").Table()` shows the adapted columns.** The default table for a
  category without real Family/Type values is chosen from what the element actually carries:
  `GetElements("Rooms").Table()` renders `Id | Name | Area (m²) | Category`, while a category
  without Family/Type and without Area (Views, Materials, Reference Planes, …) renders
  `Id | Family | Type | Category` with blank Family/Type cells. The earlier blank Family/Type
  cells came from `AdaptElementsForTable` treating a declared-but-empty `Family Name` /
  `Type Name` parameter as a real Family/Type; a value check fixes it. Any sequence of elements
  takes the element branch whatever its static type.
- **Table cell edits write back in the unit the column was rendered in.** When you edit a numeric
  cell in the desktop table, the number you type is interpreted in that column's unit — project
  units for a project-unit column, or the explicit unit the column was labelled with. The unit
  token is read from the column header and sent with the write, and superscript tokens (`m²`,
  `ft²`, `m³`, `ft³`) are recognised as well as their ASCII forms.
- **Output comes back in the order you wrote it.** `Println("before"); x.Table(); Println("after")`
  used to be summarised as before → after → table because the MCP hoisted all text in front of all
  tables. The engine now records the ordered text/table events (`output_sequence` on the REPL and
  script responses) and the summariser replays them in order. An older add-in that sends no field
  still gets the old text-first layout.
- **`BuiltInParams` lists `Category` once.** Revit exposes it through two built-in definitions
  (`ELEM_CATEGORY_PARAM_MT` and `ELEM_CATEGORY_PARAM`) with the same value; the shared duplicate
  rule used by `InstanceParams`/`Peek`/`CombinedParams` now applies here too.
- **`x.GetType().Name` is allowed again.** The sandbox refused it because `.Name` is inherited from
  `System.Reflection.MemberInfo`, though it is only a string. `Type.GetType`, `Activator`,
  `GetMethod`, `GetProperty` and the rest of the reflection API stay refused.

### 2.3 Diagnostics point at the real line and stop double-reporting

- **Compile-error columns are mapped back to the user's coordinates** (`0a31977a`, `1526f7e7`).
  A missing `;` on user line 5 reported `TestScript.cs(5,92)` — the line was right, the column 57
  too high. `#line` remaps lines but never columns, and `TimeoutRewriter` prepends `CheckBudget();`
  with no newline. The reported column now subtracts the injected prefix, and the diagnostic source
  text is the syntax tree that produced it, not the caller's text indexed with a raw line number.
- **An error is not prefixed twice** (`4bbefd7d`). Engine exceptions already carry `❌`, but
  `CodeRunner` prefixed unconditionally, producing `❌ ❌ REFUSED BY THE SCRIPT SANDBOX…`.
- **The script frame is found by submission, not path shape** (`97dcdcd5`). A gallery script whose
  `#line` named an empty document put `in :line 2` in the trace; the old locator required a
  non-empty document and a colon in the path, skipped that frame, and reported the engine's own
  `ScriptExecutor.cs:line 19` instead. It now recognises Roslyn's `Submission#0` type, a property
  of the host that no build setting can defeat.
- **One failure-marker rule for REPL and gallery** (`0b398c90`, `4ab21afa`). Both channels now
  prefix runtime and compile failures consistently. The misleading `PARTIAL RESULT` banner becomes
  `COMMITTED WORK REMAINS`: a failed `Transact` still rolls back completely, while transactions
  committed before a later failure are named and counted. The all-or-nothing `ScriptRunScope`
  envelope — which wrapped a script whenever its source merely *mentioned* a write verb — is gone;
  one engine now behaves the same on both channels.
- **Dry runs count only real transactions** (`790fa724`, `c4ae92ca`). `DocumentChanged` also fires
  when a dry-run `TransactionGroup` rolls back, replaying the same names — doubling counts
  (one `Transact` as ×2, three as ×6) and emitting a false "wrap this loop" warning. Event
  collection now stops before `RollBack()`.

### 2.4 Confined family loading and REPL file access

- **`ScriptApi.Families` for confined family loading** (`c2821d3a`). The REPL channel refused
  `Document.LoadFamily` by name, blocking the ordinary job of placing a structural section or a
  door. Wrapped in `Transact(...)`, the same call loaded the family (86 → 87 in the document). The
  new surface keeps that within the sandbox.
- **Full file access inside a configurable allowlist** (`5f61dfec`, `86742604`). Agent code can
  create, read, edit, move and delete files in allowlisted roots with no per-operation prompt.
  Raw `System.IO` and raw Revit file primitives stay banned by the symbol walk; the sanctioned
  `Files` facade checks every path at runtime. `Files.Roots` composes the execution root, the
  default AgentWorkspace and `PARACORE_AGENT_FILE_ROOTS`; protected system folders and every
  `…\Revit\Addins\…` path are refused even under an allowlisted drive. `ScriptApi.FamilyDocs.Open` /
  `Save` / `SaveAs` edit an `.rfa` inside the writable roots. Two stale refusal messages were
  corrected to describe the facade rather than a blanket "unavailable".
- **Completions come from metadata, not the open document** (`7d0cce7e`). REPL completion fired on
  every keystroke and marshalled onto Revit's UI thread to read categories and parameters. A
  read-only typing aid now reads the quoted display names from `RevitAPI.xml`, so it works with
  Revit closed.

### 2.5 Three fixes shipped in-tree with the release commit

- **`.Delete()` no longer reports success when it deleted nothing** (`0dd08ee4`,
  `CollectionUIExtensions.cs`). An empty `catch { }` counted nothing, so a delete that failed for
  every element committed an unchanged transaction and read as success. It now counts deleted /
  skipped / pinned and records failure reasons: all-failed throws `Delete failed for all N
  element(s): …`; an all-skipped delete leaves every element in place and reports through the
  consolidated ledger line, e.g. `Delete: 0 element(s), 3 skipped (3 pinned (unpin FIRST IF Revit
  allows; text notes cannot be pinned/unpinned)).` Pinned skips count as skipped, not failures.
- **`ExportImage` resolves view names properly** (`0dd08ee4`, `ScriptApi.ViewExport.cs`). A view
  name is not unique — the test model has three views named `02 - Ground Floor Plan` (FloorPlan,
  CeilingPlan, EngineeringPlan). `FirstOrDefault` silently exported whichever came first.
  Resolution now matches the full `"Name (ViewType)"` form, then the bare name, and refuses an
  ambiguous bare name with every candidate listed.
- **A template-locked view no longer yields a "clean" export with annotation showing**
  (`0dd08ee4`, `ScriptApi.ViewExport.cs`). Measured live: on a view **with** a view template,
  `SetCategoryHidden` throws `"Category cannot be hidden"` for every annotation category; counting
  only a read-back mismatch missed the whole failure and returned dimensions in the picture. Every
  template refusal is now counted and the image returned with
  `WARNING: N annotation categories stay visible … its view template locks visibility`.

### 2.6 The pipeline is a filtering history, and writes report once (`add571d3`)

The pipeline recorded every LINQ call. `Select` echoed the count it received, a loop emitted one
`1` per iteration, and a write emitted one `✓` per element — so a twelve-column delete produced
`[34 → 34 → 17 → 17 → 1 → … → 17]` and a page of near-identical `Delete: element … deleted.`
lines from inside one transaction.

- Only the source, DSL filters (`GetElements`, `WhereParam`, `Where`, `GroupByParam`) and the
  narrowing LINQ operators (`Take`, `Skip`, `TakeWhile`, `SkipWhile`, `Distinct`, `OfType`)
  emit counts. Transformations (`Select`, `OrderBy`, …) and terminals (`First`, …) are silent:
  they do not filter, so a count would either echo the previous stage or, for `Concat`/`Zip`,
  increase — which the history must never do. A narrowing operator reports only on a chain that
  started at `GetElements`: `GetElements("Walls").Select(w => new { w.Id }).Take(2).Table()` reads
  `Pipeline: [198 → 2 → table]`, while the same LINQ on a plain `List` stays silent (so a
  `Skip(1)` inside a loop emits no burst of numbers).
- `Tx.Transact` emits **one** `✓`/`✗` for the whole transaction, never one per element. A committed
  transaction that changed nothing emits no mark.
- A filter handed zero elements by the previous filter emits `⊘` (`-5`), not a second `0`. A `0`
  still means a filter with input matched nothing.
- Single `.Delete()` now shares the bulk skip rule (pinned, curtain-wall panel, curtain-wall-hosted
  instance) — it previously removed a pinned text note with no output. Both forms record into a
  per-run action ledger; the host prints **one** line after the transaction
  (`Delete: 12 element(s).`) and nothing from inside it. Dry runs discard the ledger.
- REPL output carries only what the script itself printed or returned. A declaration
  (`var w = GetElements("Walls");`) or a statement ending in `;` prints nothing — no hint text is
  injected into an empty output. The last-expression rule (drop the `;` to return a value; use
  `Println(...)` to print from a statement; use `.Table()` for a list of rows) is documented in
  `EXTENSION_METHODS.md` and the served skills instead.
- `Println(aList)` now prints the same numbered rows as leaving that list bare, one item per line,
  instead of the CLR type name (`List`1[<>f__AnonymousType…]`). Both paths share one renderer, so
  they cannot drift. Verified live: `Println(GetElements("Walls").Take(3).Select(w => new { w.Id, w.Name }).ToList())`
  and the same expression bare both give three `01 - Id = …, Name = …` rows and `Pipeline: [198 → 3]`.

Live on Revit 2025 `ForTesting.rvt`:
`GetElements("Rooms").WhereParam("Area","<",6,"m2").WhereParam("Level","02 - Ground Floor Plan").Select(…).Table()`
→ `Pipeline: [48 → 12 → 4 → table]`; a twelve-column duplicate delete → `[29 → ✓ → 17]` with one
`Delete: 12 element(s).` line; a second run with nothing to delete → `[17 → 17]` and no mark.

---

## 3. Revit add-in and Dynamo export

- **Dynamo export validates and runs without Revit** (`3b17da10`). Export Dynamo was routed through
  the in-Revit relay even though the pipeline is pure Roslyn + .NET compile + graph JSON. The modal
  refused preview and write when Revit was closed. A new desktop sidecar gateway answers the
  export RPC; Roslyn AST validation covers graph inputs/outputs and host tokens, with a structured
  `.dyn` and pre-write integrity checks. Export no longer needs a Revit session.
- **Export targets Dynamo by Revit version** (`e69220d0`, `4dc0b531`, `c3b6577d`). The engine's
  hard `dynamoVersion == '3.3'` gate blocked Graph export to Revit 2026 (3.4) and 2027 (4.0); the
  gate is removed and the `.dyn` format stays 3.3, which opens in all three. The modal now
  normalises a build-style version (`27.1.0.45`) to its marketing year (2027) — before this, every
  such machine silently exported to the wrong Dynamo folder.
- **Params descriptions reach the graph** (`6817d95e`). Graph export dropped `///` one-liners and
  `<summary>` comments above a Params property, and missed `[Unit("mm")]` because it is an
  attribute, not trivia. It now reads each member's own trivia with the Gallery's `XmlDocParser`
  and the unit attribute, so graph input labels agree with the Configurator.
- **Revit viewport multi-pick for `List<T>` parameters** (`b6ff37ae`, add-in + desktop).
  `[Select(SelectionType.Element)]` on a `List<T>` starts one `PickObjects` session and returns a
  JSON id array the hydrator resolves into real elements. `List<Wall>` filters to walls;
  `List<Element>` picks any element.

---

## 4. Desktop app

- **The welcome gate is usable and fits the screen** (`0dd08ee4`). The three feature cards did
  nothing on click; they now open the REPL, Gallery or Sentinels help guide, ordered REPL → Gallery
  → Sentinels. The hero text is shortened to what the app does, the false "Engine ready" pulse is
  removed (execution readiness depends on Revit and the add-in, which the app cannot know), the
  overlay is opaque so the Run button no longer shows through, and the layout fits a default
  800×600 window. An invalid icon alias was replaced.
- **Copy and export the filtered table, not hidden rows** (`58c41977`). The Analytics Copy button
  copied `item.data` directly, so filtering a table still put every row on the clipboard; the CSV
  download and the zero-match case fell back to the unfiltered array. The viewer now registers a
  filter-aware handler, so both export the rows on screen.
- **One derived parameter-state map drives the configurator** (`13e0fc9f`). Enabled / visible /
  disabled-reason state is resolved once and shared across the inspector, groups, playlist
  configurator and validation. A gated parameter no longer blocks Run with a false Required error.
- **Literal gallery search restored** (`36bcb872`). A fuzzy subsequence fallback let terms such as
  `Active` match unrelated scripts; every unqualified word must again be a literal substring.
- **Builder works without Revit** (`4a0a4f67`, `ca940d1b`). The Builder is design-time — it
  composes a query and generates C# locally — so it no longer requires a live Revit connection.
  Category and parameter lookups fall back to the last-seen Revit response (cached to disk) or a
  static catalog of common categories and their stable built-in parameters; the generator accepts
  built-in parameters by enum name when no numeric id is present. The earlier banner that explained
  why the Builder needed Revit, and the misleading green "System Ready" status, are gone.
- **Analytics property corrected** (`6e579a59`, `d8c92b5c`, `da1f904b`). Desktop launches are
  reported to the help-site property, only the main desktop window counts as an app open, and the
  dedicated Paracore App property is restored.

---

## 5. Paracore-Gen 2.1.4 — MCP changes

`paracore-mcp-core` and `paracore-gen`. These are the only changes in this release that belong to
Part B. Note that the **engine-side** view and annotation fixes in §2.5 are Paracore changes, not
MCP changes — the MCP side below mirrors them so both clients behave the same.

### 5.1 Charts return their data

`mcp_core/summarizer.py`. `BarGraph` / `PieGraph` / `LineGraph` used to return "Chart rendered —
check the Analytics tab." An MCP client has no Analytics tab, so it received no numbers. The
summariser now returns the grouped rows as a markdown table with the same 50-row cap, head/tail
display and totals line as `.Table()`, labelled `**Bar chart**` / `**Pie chart**` / `**Line chart**`.

### 5.2 `export_view` uses one resolver and passes the canonical name

`mcp_core/tools.py`, `mcp_core/server.py`. The MCP side uses the same resolve-then-disambiguate
algorithm as the engine: full `"Name (ViewType)"` first, bare name second, refuse an ambiguous bare
name with the candidate list. The resolved view is re-passed to `ExportImage` as
`__v.Name + " (" + __v.ViewType + ")"` — the old code passed the bare name, so a disambiguated
request could still fail inside `ExportImage`'s own resolver. The tool forwards the engine's
annotation-lock warning beside the image rather than dropping it. The doc example was corrected
from `(Floor Plan)` to the real Revit value `(FloorPlan)`.

### 5.3 Reflection boundaries are stated up front

`mcp_core/server.py` `COMMON_RULES`. An agent could previously spend several calls discovering
which reflection APIs are refused by the sandbox. The guidance now names them up front and states
that `GetType().Name` IS allowed (it only reads a type name), while `Type.GetType`, `Activator`,
`.Assembly`, `AppDomain`, `GetTypes`, `GetMethod(s)`, `GetProperty`/`GetField`/`GetMember(s)`,
`GetConstructor(s)`, `BindingFlags`, `MethodInfo`, `InvokeMember`, `dynamic` declarations and
`System.Reflection` are refused. It also gives the supported alternatives: typed checks
(`x is Wall`), `GetTypeStr/Num/Val/Int`, `NativeProperties()`, `ReflectionProperties()`,
`ReflectionMethods()`, `GetElementType()` and `ex.Message`. The refusal is a hard engine boundary,
not a style rule.

### 5.4 Skills and roadmap

The `display-visualize`, `aggregate-group`, `parameter-access` and `materials-units` skills were
updated for chart-data output and the correct `Group | Count | Total` row shape. A `ROADMAP.md`
was added to the shared core recording post-patch work (MCP Tasks, elicitation, MCP Apps /
structured content, tool annotations and capability gaps). It is planning material, not part of
this release's behaviour.

### 5.5 The MCP summary reads the new pipeline (`d37cfcf`)

`mcp_core/summarizer.py` decodes one `✓`/`✗` per write and `⊘` for a filter given zero input, and
its narrative no longer treats a marker as another stage. The `query-filter` skill teaches how to
read the history left to right — including that a raw LINQ `GroupBy` written in a user script is
**silent by design** because it is not a Paracore DSL filter — and `write-modify` tells agents to
put their own `Println(...)` after `Transact(...)`, not inside it.

---

## 6. Verification

### 6.1 Which artifact was tested

Per the rule that a green gate against a build directory answers "did I compile the right code?",
not "is the right code running?", identity was checked by hash and process start time:

| artifact | installed | matches | hash |
|---|---|---|---|
| `paracore-gen.exe` | `AppData\Roaming\paracore-data\mcp-servers\`, 2026-12-15 08:48:00 | source `dist/`, 08:48:01 | `2b47da64…f85b2d` |
| `CoreScript.Engine.dll` (Revit add-in) | `ProgramData\Autodesk\Revit\Addins\2025\Paracore\`, 08:46:08 | Release build output, 08:46:08 | `06967108…186ed` |

Revit started at **09:07:50**, after the DLL was installed at 08:46:08, so the running Revit had the
new DLL loaded. These checks were made before the version bump; the bump changes version surfaces,
not code.

### 6.2 Live results — installed build, Revit 2025, `ForTesting.rvt`

All rows below were run live against the installed build through the Paracore-Gen MCP route
(Revit 2025, 48 rooms / 198 walls / 9 levels). REPL-playground-only claims (the `Pipeline:` line,
`⊘`, the one-line write summary) were checked separately in the desktop app's REPL playground.

| check | result |
|---|---|
| connection | `ping` connected; 198 walls, 48 rooms, 9 levels |
| ambiguous view name | `export_view("02 - Ground Floor Plan")` refused, listing all 3 candidates with types |
| canonical view name | `export_view("02 - Ground Floor Plan (FloorPlan)", "tags")` exported; warning: **220** categories locked |
| no-template view | `01 - Basement Floor Plan (FloorPlan)` exported with **no** warning |
| `GetNum` non-numeric | Wall `GetNum("Base Constraint")` refused: "this parameter stores an ElementId … use GetStr" |
| `GetNum`/`GetStr` unit parity | Room 478562: `GetNum("Area")` = `GetStr("Area")` = `4.3910476878614375`; `GetNum("Area","ft2")` = `47.26484394764086` |
| unknown filter value | `WhereParam("Level","Level 1")` raised; real "Ground Level" returned `0` |
| `CombinedParams` scope | Floor 673215: Native + Instance rows only; FloorType 86313: Native + Type rows only |
| grouped/chart data | `GroupByParam("Level","Area","m2").Table()` header `Total (m²)`; a `SumParam("Area","m2")` projection header `Total (m²)` with `792.660409665185`; Bar/Pie/Line charts returned rows and totals (Bar Count 48, Total 792.6604096651853; Line Count 198, Total 709.8646927290051) |
| `BuiltInParams` | `Category` appears once |
| `GetType().Name` | allowed → `Wall`; `GetMethod(...)` refused |
| Files facade | wrote/read/deleted a file in `AgentWorkspace`; write into the Revit Addins folder refused |
| output order | `Println("before"); …Table(); Println("after")` returned before → table → after |
| compile error mapping | missing `;` on user line 5 reported `script(5,10)` with the caret under the line |
| sandbox refusal | single `❌ REFUSED BY THE SCRIPT SANDBOX` (no double prefix) |
| pinned delete (single) | pinned text note 629978: skipped, still exists; ledger line `Delete: 0 element(s), 1 skipped (pinned — …)` |
| pinned delete (bulk) | 3 pinned text notes: `Delete: 0 element(s), 3 skipped (3 pinned (…))`; all 3 ids still exist |

The extension's gRPC surface was checked against the desktop app's because both talk to the same
Revit engine but keep separate clients. The proto files are byte-identical (`5468d757…e211d0`), the
extension loads it dynamically at runtime (no stale static stubs), both target `localhost:50051`
over HTTP/2, and the generated Python stubs in all shipped locations are byte-identical
(`5cb293e3…b71ea`) and carry the current fields.

### 6.3 Regression gate

| suite | result |
|---|---|
| `paracore-gen` pytest | **212 passed** |
| built-exe tool/skill probe (`probe_installed_tools.py`) | **61 / 61 passed** |
| `paracore-model` pytest | **59 passed** |
| `paracore-family` pytest | **59 passed** |
| `paracore-forge` `tests/smoke_offline.py` | **199 passed, 0 failed** |
| `git diff --check` (all six repos) | clean — only LF→CRLF informational warnings |

**Not verified in this patch:** Revit 2026/2027 (only 2025 was live), the installers themselves,
and the VS Code extension's UI end-to-end — its two wire calls were driven directly over gRPC.

---

## 7. Complete commit inventory

### 7.1 `paracore` — 35 functional commits (`22ffabc4..4dd36323`) + 3 in-tree fixes

Naming (3): `dd7519b9`, `76151960`, `81acfd12` — complete the Paras Takeoff rename in engine,
gates and docs; keep pack DLL identity as `Paracore.TakeOff`.

Dynamo export (5): `6817d95e`, `e69220d0`, `4dc0b531`, `c3b6577d`, `3b17da10` — Params
descriptions, version targeting, version-gate relaxation, build-style version normalisation,
validation and Revit-free export.

Engine accuracy and performance (8): `790fa724`, `3bc4c276`, `4c2033f4`, `c50621a6`, `0c440408`,
`14260a94`, `df3f456d`, `c2821d3a` — dry-run counts, honest `Table()`, unknown filter values,
non-numeric `GetNum`, native-property perf, `CombinedParams` scopes, `ScriptApi.Families`.

Diagnostics and failure reporting (7): `0a31977a`, `1526f7e7`, `97dcdcd5`, `4bbefd7d`, `4ab21afa`,
`c4ae92ca`, `0b398c90` — column mapping, line/stack reporting, submission locator, double-prefix,
one engine one behaviour, dry-run event guard, unified failure markers.

REPL (3): `7d0cce7e`, `5f61dfec`, `86742604` — metadata completions, allowlisted file access,
corrected refusal messages.

Add-in and selection (1): `b6ff37ae` — viewport multi-pick for `List<T>`.

Desktop app and analytics (7): `13e0fc9f`, `58c41977`, `36bcb872`, `4a0a4f67`, `6e579a59`,
`d8c92b5c`, `da1f904b` — parameter-state map, filtered-table export, literal gallery search,
Builder banner, analytics properties.

In-tree fixes shipped in `0dd08ee4` (3): bulk-delete reporting, `ExportImage` view disambiguation,
template-lock annotation warning (§2.5).

Pipeline and write output (§2.6): `add571d3` — filters-only counts, one write mark per transaction,
`⊘` for an empty-input filter, single/bulk `Delete` sharing the skip rule, and the consolidated
write-summary ledger. Narrowing operators (`Take`, `Skip`, …) reporting their count on a
`GetElements` chain is a later in-tree change on top of this inventory.

Units and rounding (§2.2): a later change on top of this inventory — `GetNum` returns the project's
display unit when no unit is given, tables show the full value and label the unit in the header,
and table cell edits write back in the column's unit. Touches `ElementParamExtensions`,
`ElementExtensions`, `CollectionAggregateExtensions`, `Output`, `UnitExtensions`,
`EXTENSION_METHODS.md`, the `summarizer.py` cell formatter, and the desktop table viewer.

### 7.2 `paracore-mcp-core` — 2 release commits (`a71aefe`, `d37cfcf`) + 1 preceding (`8de5838`)

Chart-data output, view-disambiguated export, reflection guidance, skill updates and `ROADMAP.md`;
the preceding commit reworded the file-access policy refusal. `d37cfcf` teaches the served skills
and summariser the new pipeline markers (§5.5).

### 7.3 `paracore-gen` — 3 release commits (`f752b87`, `06fe087`, `f254725`)

Bump to 2.1.4; regression tests and release documentation. `f254725` adds the pipeline decoder and
bundled-skill regressions (212 tests now pass).

---

## 8. Versioning

`paracore` versions as **one unit**: engine, Revit add-in, desktop app and VS Code extension all
carry `4.9.1`. `scripts/Set-Version.ps1` is the only writer of the stored surfaces; the build
scripts read `VERSION` before building.

`paracore-gen` versions independently from its own root `VERSION` via its own `Set-Version.ps1`
(`VERSION`, `pyproject.toml`, `uv.lock`) — this release is `2.1.4`. `paracore-mcp-core` is a
library with no version number; its identity is the `CORE_VERSION` short SHA baked into the exe.

---

## 9. Release readiness — READY

All four assets are collected on this page. The engine, add-in and MCP fixes are verified live on
the installed build; the extension is repackaged with no code change. The §2.6 pipeline redesign
was also checked live after installation — the room chain returns `[48 → 12 → 4 → table]`, a
twelve-column delete returns `[29 → ✓ → 17]` with a single `Delete: 12 element(s).` line, and a
no-op second run returns `[17 → 17]` with no mark. The `Println(list)` renderer was also confirmed
live in the desktop REPL playground — with and without `Println(...)`, the same list prints identical
`01 - …` rows and `Pipeline: [198 → 3]`. No known defect blocks the patch release.
Post-patch enhancements are recorded in `paracore-mcp-core/ROADMAP.md` and are explicitly **not**
part of this release.
