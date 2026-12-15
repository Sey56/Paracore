# 🧩 Paracore Extension Methods Reference

A comprehensive guide to every extension method the **engine** provides on Revit elements and collections in Paracore scripts. All methods are globally available in the REPL and in all scripts.

⚠⚠ **This document is ENGINE-ONLY.** It lists the methods the generic engine provides. The engine and the add-in are always free and generic, so there is no `#PRO-ONLY` region, no stripped variant, and no second copy with different content. A method supplied by a consumer's own **pack** is documented with that consumer, never here.

This document has TWO halves, and only one of them is written by hand.

**The prose** (everything down to §17) is hand-authored: it explains *how* to use the methods, and
carries the traps, the recipes and the worked examples. Keep it here.

**Appendix A — the API index** is **GENERATED from the engine source** by
`paracore/scripts/gen-ext-methods.py`. It lists every extension method and every global `ScriptApi`
member with its exact signature and the file it lives in. Regenerate it with `--write`; `--check`
fails when it is stale. ⚠ **Do not hand-edit the region between the `GENERATED:EXT-INDEX` markers** —
the next `--write` discards it, and every copy of this file in the other MCPs is rebuilt from here.

⚠ **Appendix A is EXHAUSTIVE, and it is the ONLY place the engine API is inventoried.** Every
`public static … (this …)` declared under `CoreScript.Engine/` appears there, and so does every
`public static` member of the `ScriptApi*` partials. (Host plumbing that a script cannot call — the DI
registration `AddCoreScriptEngineServices` in `ServiceCollectionExtensions.cs` — is deliberately out of
scope.) A method supplied by a consumer's own **pack** is documented with that consumer,
never here.

> [!NOTE]
> All extension methods work identically in the **REPL** and in **Gallery scripts**. They are standard C# extension methods available everywhere the engine runs.

> [!TIP]
> All collection extension methods are **fully generic** — they preserve the specific element type (`Wall`, `FamilyInstance`, etc.) throughout the entire fluent chain.

> [!IMPORTANT]
> **Script Rules:** Top-level statements only — no `namespace`, `class Program`, or `Main()`. All namespaces pre-imported — never write `using` or fully-qualified names. No `FilteredElementCollector` — use `GetElements<T>()` or `GetElements("Category")`. No `IExternalApplication`/`IExternalCommand`.

---

## 📦 Element Retrieval

SYSTEM FAMILIES (`Wall`, `Floor`, `Room`, `Ceiling`, etc.):
```
GetElements<Wall>()      → typed Wall instances, no category string needed
GetElements<WallType>()  → typed wall type definitions
GetElements("Walls")     → untyped Element list (use only when necessary)
```

LOADABLE FAMILIES (Doors, Windows, Furniture, Columns, etc.):
```
GetElements<FamilyInstance>("Doors")  → typed FamilyInstance, door category
GetElements<FamilySymbol>("Doors")    → typed type symbols (door family types)
GetElements("Doors")                  → untyped Element list
```

⚠⚠ **INSTANCES MEAN INSTANCES — a category with none returns ZERO, not its types.**
`GetElements("Doors")` and `GetElements<FamilyInstance>("Doors")` return the doors **in the model**.
On a project with no doors they return an **empty list** and report the zero **naming what they
resolved to** — `[INFO] "Doors" resolved to category "Doors" (id -2000023), which has 0 instances in
this document.` They never substitute the door **types**. Types are still reachable, but only by
**asking** for them:

```
GetElements<FamilySymbol>("Doors")   → the door symbols (the types)
GetElements<WallType>()              → the wall types
GetElements("WallType")              → a name that is itself a type name
```

⚠ Why this matters: an `ElementType` returned in place of an instance is a **routing key**, not a
label. `.Count()` would count types as instances, `.Delete()` would remove **every instance** of
them, and `.SetVal()` would write to the TYPE — silently repricing every instance at once. Until
2026-10-14 an "automatic type fallback" did exactly that for any category with no matching Revit
class (Doors, Windows, Furniture, Columns, Roofs) whenever the model had 0 instances of it.

⚠ **A category name is not a class name.** The string in the parentheses is the **PLURAL category
name** — `"Walls"`, `"Doors"`, `"Structural Columns"`. The space is optional: `"StructuralColumns"`
resolves to the same category (matching ignores case, spaces and underscores, and accepts the
singular). ⚠⚠ **SUBCATEGORIES RESOLVE TOO, AT ANY DEPTH** — `"Property Lines"` is a subcategory of
**Site**, not a top-level category, and it resolves exactly like one. Before 2026-10-31 the lookup
walked only the top level, so every nested category answered a confident zero.

⚠ **A CLASS is accepted in the parentheses as well** — `GetElements("PropertyLine")` is
`GetElements<PropertyLine>()` — but it must be spelled **exactly** as intellisense gives it. A class
name never contains a space: `"Property Line"` is the **category**, and it resolves as one. Never
write a space into a class name.

For a **loadable** family the CLASS goes in the angle brackets and the CATEGORY in the parentheses —
Structural Columns are loadable, so it is `GetElements<FamilyInstance>("Structural Columns")`
(**there is no `StructuralColumn` type**). A **system** family needs no category at all:
`GetElements<Wall>()`.

Single-element: `GetElement("name-or-id")` | Discovery: `GetMagicNames()`, `GetCategories()` —
both list categories at **any depth**, subcategories included.

---

## 📖 Table of Contents

1. [Element: Parameter & Property Accessors (Read)](#1-element-parameter--property-accessors-read)
2. [Element: Type-Level Accessors](#2-element-type-level-accessors)
3. [Element: Smart Write Methods](#3-element-smart-write-methods)
4. [Element: Identity & Discovery](#4-element-identity--discovery)
5. [Element: Specialized Door/Window](#5-element-specialized-doorwindow)
6. [Element: Materials & Sustainability](#6-element-materials--sustainability)
7. [Element: Geometry](#7-element-geometry)
8. [Element: Revit UI Actions](#8-element-revit-ui-actions)
9. [Collection: Filtering](#9-collection-filtering)
10. [Collection: Sorting](#10-collection-sorting)
11. [Collection: Grouping & Aggregation](#11-collection-grouping--aggregation)
12. [Collection: Bulk Write](#12-collection-bulk-write)
13. [Collection: Revit UI Actions](#13-collection-revit-ui-actions)
14. [Collection: Notebook Export](#14-collection-notebook-export)
15. [Numeric & Unit Helpers](#15-numeric--unit-helpers)
16. [Global ScriptApi Methods](#16-global-scriptapi-methods)
17. [Complete Fluent Chain Examples](#17-complete-fluent-chain-examples)

---

## 1. Element: Parameter & Property Accessors (Read)

### GetStr — parameter value as string

```csharp
// Resolution chain: Level → LookupParameter → BuiltInParameter → C# Property → NativeProperties → Type
GetElements("Walls").First().GetStr("Comments")        // "North wall"
GetElements("Walls").First().GetStr("Fire Rating")      // "2 hr"
GetElements("Walls").First().GetStr("Room Bounding")    // "1" or "0" (yes/no checkbox)
GetElements("Walls").First().GetStr("Level")            // "02 - Ground Floor Plan" (via NativeProperties)
```

**"Level" resolution**: GetStr("Level") works on ALL categories. Walls → NativeProperties LevelId, Structural Framing → "Reference Level", Columns → "Base Level", Doors/Windows/Rooms → built-in "Level" parameter. Uses category-specific fallback chain: Reference Level → Base Level → Base Constraint → Native LevelId.

**Unknown parameters**: a name that the element's **category does not declare at all** is an error.
`GetStr`, `GetNum` and `GetInt` throw an `InvalidOperationException` naming the category and
suggesting the closest real name:

```text
GetNum("Top Offset"): there is no "Top Offset" parameter in Category Doors.
Did you mean "Top Level Offset"? Use .CombinedParams().Table() to list the real names.
```

⚠ **A wrong NAME raises; an empty VALUE does not.** Before 2026-11-07 a misspelled name silently
returned `""` or `0`, and a table printed that as a measurement. The engine now separates the two
cases that looked identical: a name no element of that category declares is a mistake and throws;
a name the category *does* declare, but this particular element has no value for, still returns
`""` / `0` — a legitimate empty cell in a mixed set. `WhereParam` / `GroupByParam` / `SumParam` /
`OrderByParam` also check the name against the whole set and throw, because one wrong name makes an
aggregate silently zero. To tell **"undeclared"** from **"empty"** on one element, ask:

```csharp
GetElements("Walls").First().HasParam("Fire Rating")    // true
GetElements("Walls").First().HasParam("Fire Ratng")     // false — a typo, not an empty value
GetElements("Walls").First().HasParam("Id")             // true — answered from the element itself
```

⚠⚠ **The throw is a contract for CODE YOU WRITE, and it stops at a pack.** A **pack** (takeoff,
BOQ, clash …) is a compiled product that ships its own fallbacks, so it legitimately *probes* names
whose absence is the normal answer — `sym.GetNum("b", "m")` for a rebar width, or
`el.GetStr("Structural Material")` which only structural categories declare. When the read comes
from a **pack assembly** (one that implements `IParacorePack`), the engine keeps the older,
released contract: it warns and returns `""` / `0` instead of throwing. Verified 2026-11-09:
with the throw reaching them, `paras-takeoff`'s export finished with **zero** collected sections
and five sections died on their first element, because `HasParam("b")` is `false` on Structural
Foundations and `HasParam("Structural Material")` is `false` on Doors and Ceilings. A script still
throws for both, which is the point: `GetNum("Base Offset")` on a Door is a mistake, and a typo in
a BOQ must never read as a measured zero. If you are writing a pack and *want* the strict answer,
ask `HasParam(...)` yourself.

### GetNum — parameter value as double

```csharp
wall.GetNum("Area")                   // 14.52 — PROJECT unit (m² here), EXACT
wall.GetNum("Unconnected Height")     // 2.8 — PROJECT unit (m here)
wall.GetNum("Area", "ft2")            // 156.25 — explicit unit override

// ⚠ MEASURED on TestModel.rvt: a wall whose exact length is 5.065 m
wall.GetNum("Length", "m")            // 5.065…   ← EXACT, not rounded
wall.GetNum("Length", "m", 2)         // 5.07     ← rounded, because you asked
wall.GetNum("Width", "mm")            // 915.000… exact
```

⚠⚠ **MISSING UNIT = THE PROJECT'S DISPLAY UNIT (2026-12-15).** `GetNum("Area")` used to
return 47.26 (internal ft²) while `GetStr("Area")` returned 4.391 (m²) for the same metric room —
an unlabelled number in a unit the caller never chose. Now an omitted unit means the project's own
display unit (the one `GetStr`/`GetVal` use), so all three accessors agree. It is EXACT unless you
pass `decimals`; an explicit unit is still an override. This is a display rule only — filters,
sums and aggregates keep working in internal feet.

⚠⚠ **ONE RULE FOR EVERY ACCESSOR (2026-11-12): `decimals = -1` means "do not round".**
`GetNum`, `GetStr`, `GetVal`, `GetTypeStr`, `GetTypeVal`, `OutputUnit`, `FormatUnit`,
`FormatValueOnly` and `RoundTo` ALL accept `decimals` and ALL default to `-1`. Omit it and the value
is exact; pass it and the value is rounded to that many decimals. There is no accessor left whose
precision is hidden, and none whose precision you cannot choose.

A rounded number that is then summed is a wrong number: before 2026-10-27 `GetNum` defaulted to 2,
so 5.065 m came back as 5.07, a 915 mm door became 0.91 m, and summing 2-dp wall areas gave
**95.23 m² against 95.2417 exact** on a nine-wall model — the loss growing with the building.
Until 2026-11-12 the *display* helpers still defaulted to 2, so the same trap existed on the SHOW
side; that asymmetry is gone.

- For a number to COMPUTE with: `.GetNum(name, unit)`.
- For a string to SHOW: `.GetVal(name, unit, 2)` or `.FormatUnit(unit, 2)` — state the precision.
- The rounding mode is **half away from zero** (5.065 → 5.07), not .NET's default banker's
  rounding, which would give 5.06 on a value that lands a hair below the midpoint.

⚠⚠ **UNIT-CARRYING VALUES (2026-12-15).** `GetNum`, `GetVal`, `GetStr`, `GetTypeNum`,
`GetTypeStr`, `GetTypeVal`, `SumParam` and `GroupByParam(...).Total` return `UnitValue` /
`UnitText` — structs that convert implicitly to `double` / `string`, so every existing
comparison, sum and `Println` keeps working unchanged. They exist so a `.Table()` can put the
unit in the column **header**:

```csharp
GetElements("Rooms")
  .WhereParam("Area", "<", 6, "m2")
  .Select(rm => new { rm.Id, rm.Name, Level = rm.GetStr("Level"), Area = rm.GetNum("Area", "m2", 3) })
  .Table()
// Id | Name | Level | Area (m²)          ← unit in the header, cells stay bare numbers
// 469267 | WC 7 | 02 - Ground Floor Plan | 3.406
```

- The header unit is the unit the accessor was asked for (`"m2"` → `m²`), or the project's
  display unit when no unit was passed (`GetNum("Area")` → `Area (m²)` in a metric project).
- A column the engine cannot attribute keeps its bare name (`Id`, `Name`, `Level`).
- Default `GetElements("Rooms").Table()` labels its `Area` column with the project unit too:
  `Id | Name | Area (m²) | Category`. This Area fallback applies to elements with no real
  Family/Type values that declare `Area` (Rooms, Areas); other categories without Family/Type
  (Views, Materials, Reference Planes, …) keep `Id | Family | Type | Category` with blank
  Family/Type cells.
- Cells stay bare numbers so the column remains numeric: summable, comparable, and editable in
  the table UI — a value you type back into `Area (m²)` is in m². In the serialized table a
  `UnitValue` cell is the number itself and a `UnitText` cell is the text itself — never
  `{"Value": …, "Unit": …}` (2026-12-15: the raw struct used to leak into cells).

Falls back to C# properties via Reflection if the parameter isn't found.

### GetInt — parameter value as integer

```csharp
wall.GetInt("Room Bounding")          // 1 or 0 (yes/no checkbox)
beam.GetInt("Number of Studs")        // 3
```

### GetVal — formatted value string

```csharp
// Measured on TestModel.rvt, first wall (Area 15.645 m²; project Area accuracy = 1):
wall.GetVal("Area", "m2", -1)         // "15.644999999999998 m²"   exact
wall.GetVal("Area", "m2", 2)          // "15.64 m²"                 rounded, because you asked
wall.GetVal("Area", "m2", 3)          // "15.645 m²"
```

⚠⚠ **NO LONGER WYSIWYG (2026-11-12).** `GetVal(name)` used to return `AsValueString()` verbatim —
exactly the string in the Revit Properties palette. That string inherits the PROJECT's display
accuracy, which the caller cannot change: with Area accuracy set to 1, a wall of 0.477 m² printed as
**`0 m²`** and the quantity disappeared. Numeric parameters are now read from `AsDouble()`,
converted to the parameter's OWN display unit and returned exact unless `decimals` is supplied, so
`GetVal("Area")` and `GetStr("Length")` take `decimals` too. Text, ElementId and yes/no values are
still Revit's own strings. If you actually want the palette string, read `AsValueString()` off the
`Parameter` yourself.

### GetVal with unit

```csharp
wall.GetVal("Area", "m2")             // "15.644999999999998 m²"   exact — decimals defaults to -1
wall.GetVal("Area", "m2", 2)          // "15.64 m²"                 explicit rounding
```

---

## 2. Element: Type-Level Accessors

All instance-level getters have type-level equivalents:

```csharp
column.GetTypeStr("Material")         // "Concrete - C-25"
column.GetTypeNum("b", "mm")          // 250
column.GetTypeNum("h", "mm")          // 300
column.GetTypeInt("Usage")            // 0
column.GetTypeVal("Cost")             // "25.00"
```

`GetElementType()` returns the `ElementType` for any instance.

### Type-level writers — write through to the element's TYPE

⚠ Every reader above has a writer, and the writers are **type-level**: they set the parameter on
`e.GetElementType()`, so **every instance of that type changes at once**. That is the point of them —
you cannot set a type parameter per instance. If you want one element only, use the instance setter
(`SetVal` / `SetNum`) and make sure the parameter is an instance parameter.

```csharp
column.SetTypeVal("Cost", "30.00")        // SetVal on the ElementType
column.SetTypeVal("b", 250, "mm")              // with unit conversion
column.SetTypeNum("h", 300, "mm")              // numeric + unit, SetNum on the ElementType
```

All three are `void` — they return nothing, so they **end** a fluent chain. To write a type parameter
across many elements without touching each one, use `SetTypeParam` (§12).

⚠ **Call them on an INSTANCE.** A `Wall` DOES have an `ElementType` (`WallType`), so a wall instance
works. What did NOT work — fixed 2026-10-27 — was calling them on the **type itself**
(`GetElements<WallType>().First().SetTypeVal(...)`): `Element.GetTypeId()` returns **-1** for an
`ElementType`, so `e.GetElementType()` was `null` and the `?.` turned the write into a silent no-op
with no throw and no warning. `GetElementType()` now returns the element when it is itself a type, so
a type receiver writes to that type. The same root cause made `TypeParams()` return **0 rows** on a
type while `InstanceParams()` returned all of them.

### ⚠⚠ The ACCIDENTAL type write — and how it is caught

`e.LookupParameter(name)` on an **instance** also finds the **type's** parameters — Revit projects
them — so `SetNum` / `SetVal` can land on the type without saying so. Measured 2026-10-14 on a
5-window model: one `SetNum("Width", 1511, "mm")` on ONE window reported `created 0 · modified 8` —
the four windows **and** their four host walls, re-cut.

`SetNum` and `SetVal` now **report** it, once per (type, parameter):

```
⚠ "Width" is a TYPE parameter on Windows_Sgl_Plain: 910x910mm — this writes to the TYPE, so all 4
  instance(s) of it change together (and any host opening they cut is re-cut). For ONE instance
  only: .NewType("<name>") and set the parameter on the returned symbol.
```

⚠ It INFORMS, it never refuses — writing a type is legitimate and often intended. The helpers:

```csharp
p.IsTypeParameter()             // true when this Parameter lives on an ElementType
e.TypeInstanceCount()           // how many elements use this element's type — the blast radius
win.NewType("PC 1511x1350mm")   // duplicate the type, assign it to THIS instance, return it
win.SwapSymbol(otherSymbol)     // re-type, and REPORT the parameter delta
```

`NewType` is the escape hatch: after it, a parameter write has a blast radius of **one**. It is
idempotent by name — a type of that name already on the family is reused, so a re-run converges
instead of littering the model with "Type 2", "Type 3".

⚠⚠ **`SwapSymbol` reports what the swap CHANGED.** `fi.Symbol = sym` is a one-line assignment that
can resize the element: swapping four windows to a fixed family silently took them 1400 mm → 1050 mm
(25 %), committed, re-cut the walls, and said nothing. `SwapSymbol` lists every parameter whose value
differs between the old and the new type, and how many instances share the new type:

⚠ The block below is the tool's OUTPUT, not C# — a bare fence on purpose, so
`scripts/check-skill-snippets.py` does not try to compile it. ⚠ Tagging it `csharp` made it the gate's
ONLY fatal finding across 185 fences / 5 repos: CS1056 on `✅`, `→`, `·` and `⚠`.

```
✅ Swapped 359617 → Windows_Sgl_Plain: 1511x1350mm   (1 parameter(s) changed · 1 instance(s) now use this type)
   ⚠ the geometry these drive changed with the swap:
     Width: 1400 → 1511
```

---

## 3. Element: Smart Write Methods

### SetNum — set a numeric value with unit conversion

```csharp
wall.SetNum("Unconnected Height", 3.0, "m")   // converts 3.0m → internal ft, sets parameter
wall.SetNum("Base Offset", -150, "mm")         // converts -150mm → internal ft
```

Wraps in a transaction automatically if one isn't active.

### SetVal — THE smart setter

```csharp
wall.SetVal("Comments", "New comment")         // String
wall.SetVal("Unconnected Height", 3.0)         // Double
wall.SetVal("Room Bounding", 0)                // Int (yes/no checkbox — 0 = unchecked)
wall.SetVal("Level", "Level 2")                // ElementId resolved by name
wall.SetVal("Mark", "A-12")                    // String parameter
```

### SetVal with unit

```csharp
wall.SetVal("Unconnected Height", 2800, "mm")  // converts from mm
column.SetVal("Base Offset", -0.15, "m")       // converts from m
```

When no unit is specified for a Double parameter, the handler defaults to the parameter's own display unit (via `GetUnitTypeId()`).

### A write that cannot happen RAISES — it does not report success

`SetNum` and `SetVal` refuse two cases with an `InvalidOperationException` instead of writing
nothing and letting the transaction report success:

```csharp
wall.SetNum("Top Offset", 100, "mm")
// wall's Top Constraint is Unconnected → Top Offset is read-only
// InvalidOperationException: SetNum("Top Offset"): the parameter is READ-ONLY on Wall 359588
// and cannot be modified. Revit marks a parameter read-only when another value drives it …
// Nothing was written.

wall.SetVal("Fire Ratng", "2 hr")
// InvalidOperationException: SetVal("Fire Ratng"): no parameter of that name on Wall 359588
// or its type. Did you mean "Fire Rating"? Use .CombinedParams().Table() to list the real names.
```

⚠ **Why this is an error and not a warning.** These used to print a one-shot `⚠` and return —
and the enclosing transaction still reported `✅ COMMITTED · modified 0`. So a misspelled name or
a read-only target produced a green checkmark for a write that never happened, and from the
second attempt in a session, not even the warning. A rejected write is not a successful one.

⚠ **Consequence for bulk writes.** `.SetParam()` over a collection runs in ONE transaction, so
the first element that refuses aborts the whole write and nothing is applied. That is deliberate:
writing 6 of 9 walls and reporting success is exactly the outcome this prevents. Narrow the
collection first — e.g. filter to the elements where the parameter is writable — and retry.

### A geometric write can cascade — read the transaction report

`modified 23` for a single-element write is not a bug. Revit reports every element it had to
recompute, and changing a wall's geometry moves what depends on it.

Measured 2026-10-29 on TestModel: `SetNum("Base Offset", 200, "mm")` on ONE wall modified
10 elements, created one internal element, and broke a room enclosure — `COOK 4` dropped from
5.13 m² to 0 m², because the wall stopped bounding the room. The same write on `Comments`
reported `modified 1`.

⚠ So: **a `modified` count larger than the number of elements you passed is information, not
noise.** Read it. After a geometric write, re-read what depends on the element — room areas,
hosted doors, joins — instead of assuming only the element you named changed.

### Revit dialogs raised during a call are answered by a watcher — and reported

A Revit modal dialog blocks its UI thread, which would hang the call. A resident watcher answers
the ones it is allowed to and records them; the tool result then carries:

```
⚠ REVIT SHOWED A DIALOG WHILE THIS CALL RAN — the watcher answered it to unblock you.
   title   : Autodesk Revit 2025
   message : …
   buttons : OK, Cancel   ->   pressed: OK
```

What it will and will not do:

- **Only inside a call.** Outside a Revit round-trip it touches nothing, so a dialog you opened
  yourself is never answered.
- **Never presses `Delete`.** A dialog offering OK + Delete is left for a person — discarding an
  edit is the operator's decision, not the agent's.
- **Some dialogs always go to the human** — sign-in, licensing, and anything it cannot classify
  as a failure report.
- Kill switch `PARACORE_WATCH_DIALOGS=0`; log `%APPDATA%\paracore-data\logs\DialogWatcher.txt`.

⚠ If the report says a dialog was answered, **say so in your reply**. The user did not see it
handled and did not choose the answer.

---

## 4. Element: Identity & Discovery

### Reflection discovery

```csharp
wall.ReflectionProperties().Table()   // all C# properties on Wall
wall.ReflectionMethods().Table()      // all C# methods on Wall (public, not Object)
```

### Parameter discovery

```csharp
wall.BuiltInParams().Table()          // built-in parameters with current values (each row once)
wall.InstanceParams().Table()         // instance parameters: Name, Storage, Value
wall.TypeParams().Table()             // type parameters on the element's family type
wall.CombinedParams().Table()         // this element's own scope + native: type element → Type rows, instance → Instance rows
wall.ParamsDict()                     // Dictionary<string,string> of all params
wall.NativeProperties()               // Category, Level, Workset, etc.
wall.GetType().Name                   // "Wall" — the runtime type name IS allowed (2026-12-15)
```

⚠ `BuiltInParams` lists a parameter once. Revit exposes `Category` through two built-in
definitions (`ELEM_CATEGORY_PARAM_MT` and `ELEM_CATEGORY_PARAM`) carrying the same value; the
list used to show `Category` twice. The same duplicate rule as `InstanceParams`/`Peek`/`CombinedParams`
(name + storage type + value) now applies here.

⚠ `x.GetType().Name` is allowed again. The sandbox used to refuse it because `.Name` is
inherited from `System.Reflection.MemberInfo`, even though it is only a string. The rest of the
reflection API (`Type.GetType`, `Activator`, `GetMethod`, `GetProperty`, `GetTypes`, …) stays refused.

### Element snoop — Peek

```csharp
wall.Peek()                           // dumps EVERY parameter as a table; returns the element
GetElements("Walls").Peek()           // snoop each element in turn; returns the collection
```

`Peek` is the discovery shortcut for *"what does this thing actually have?"* — one row per parameter
with `Parameter | Storage | StringValue | NumericValue | UIValue`, the last being the exact string
Revit's Properties palette shows. ⚠ `StringValue` follows `GetStr`, so since 2026-11-12 numeric
values in that column are EXACT rather than palette-rounded; `UIValue` is still Revit's own string.
Both overloads are **read-only** and chainable.

### Identity helpers

```csharp
wall.Matches("HCB")                   // fuzzy match against Type Name + Family Name
wall.FamilyName()                     // "Basic Wall"
wall.GetStr("Family and Type")        // full identity string
```

### ElementId → Element

```csharp
id.ToElement(doc)                     // ElementId / long / int → Element (null if it is gone)
```

Three overloads — `ElementId`, `long`, `int` — each taking the `Document` as the second argument. It
exists so an id read out of a parameter (a `LevelId`, a `GroupId`, an `OwnerViewId`) can be resolved
without an `ElementId` cast.

---

## 5. Element: Specialized Door/Window

### Orientation (stable regardless of flips)

```csharp
door.RoomFrom()                       // "LIVING ROOM"
door.RoomTo()                         // "CORRIDOR"
door.RoomAccess()                     // alias for RoomFrom
door.RoomDestination()                // alias for RoomTo
door.Handing()                        // "LH" or "RH"
door.HingeSide()                      // "Left" or "Right"
door.IsHandFlipped()                  // true/false
door.IsFacingFlipped()                // true/false
door.FindSwingArc()                   // largest Arc in geometry (swing path)
```

### Standard door filter

```csharp
// Exclude curtain-wall-hosted glass doors
GetElements<FamilyInstance>("Doors").StandardDoor().Table()
// → 33 standard doors (out of 40 total)

door.IsStandardDoor()                 // true if NOT hosted on a Curtain Wall
```

---

## 6. Element: Materials & Sustainability

```csharp
wall.Materials().Table()              // all Material objects on the element
wall.MaterialNames()                  // IEnumerable<string>: "Concrete - C-25", "Plaster - Cement"
wall.GetMaterialNames()              // comma-separated string
```

---

## 7. Element: Geometry

```csharp
wall.GeometrySummary()                // recursive: Solids, Curves, Arcs in world space
room.GetZSpan()                       // (Bot, Top) — the room's world Z band, internal feet
```

⚠ `GetZSpan()` returns a **world Z band in internal feet**, not a height. `Bot` is
`Level.Elevation + BaseOffset`; `Top` is `Bot + UnboundedHeight`, and `UnboundedHeight` is the
height to the upper-limit **plane** — it does not subtract geometry intruding into the room, so
this is the design band, not an as-built bounded height. A room that is unplaced or not properly
enclosed reports a non-positive `UnboundedHeight`; the method then falls back to the level /
upper-limit arithmetic the UI uses, and if the result is still degenerate it forces a 10 ft span
(and returns `(0, 10)` for a null room). Convert with `.OutputUnit("m")` before showing a number.

### ⚠⚠ Face references — and the one-call dimension chain

A dimension chain runs **face to face**, not centreline to centreline, and building one used to take
about forty lines of plumbing: `get_Geometry(new Options { ComputeReferences = true })` → walk to the
`PlanarFace`s → filter by normal → convert to millimetres → match each plane by hand. That is now one
call:

```csharp
// The whole top-wall chain, on a line 900 mm above it. Harvests the wall faces itself.
ActiveView.ChainDim("X", 8400, 0, 150, 3150, 3265, 5065, 5215);

// Several chains: harvest ONCE, then chain against the index.
var faces = Doc.FaceRefs();                        // every wall's vertical planar faces
ActiveView.ChainDim(faces, "X", 8400, 0, 150, 3150, 3265, 5065, 5215);
ActiveView.ChainDim(faces, "Y", 6100, 0, 150, 2245, 3275, 5225, 7350, 7500);
```

`ChainDim(view, axis, lineMm, planes…)` — `axis` is `"X"` or `"Y"`, `lineMm` is where the DIMENSION
LINE sits on the other axis (put it clear of the geometry; a chain laid on a wall is unreadable), and
`planes…` are the model planes in millimetres. It returns the `Dimension`.

The pieces, if you need them separately:

```csharp
GetElements("Walls").FaceRefs()      // FaceRefIndex — every vertical planar face, indexed by plane
Doc.FaceRefs()                       // the same, over every Wall in the document
wall.SideFaceRefs()                  // IReadOnlyList<FaceRef> — that wall's two SIDE faces
faces.All                            // IReadOnlyList<FaceRef> — Axis, Mm, Ref, Owner
faces.Nearest("X", 3150)             // the FaceRef on that plane, or null
faces.Array("X", 0, 150, 3150)       // ReferenceArray, ready for Doc.Create.NewDimension
faces.Misses                         // the planes that did NOT resolve — read this
```

⚠⚠ **CHECK `Misses` AFTER A CHAIN.** A plane that does not resolve is silently absent from the
`ReferenceArray`, so a chain that lost one produces segments that are plausible and wrong. A face
whose reference is null is SKIPPED, never guessed at; `Nearest` also records a miss when the closest
face is further than its tolerance (default 2 mm) — a face 40 mm off is a different plane, not a
rounding error.

⚠ A face's position is its own origin in millimetres, and only **vertical** faces are harvested (a
normal with a Z component is skipped). Solids nested inside a `GeometryInstance` — a loadable
family's own geometry — carry no usable reference, so they are deliberately not offered as
dimension targets.

---

## 8. Element: Revit UI Actions

```csharp
element.Select()                      // select in UI, returns element (chainable)
element.Zoom()                        // zoom to fit
element.Isolate()                     // temporarily isolate in active view
element.Hide() / element.Unhide()     // hide/unhide in active view
element.Delete()                      // delete from document; prints a confirmation line
```

---

## 9. Collection: Filtering

All filters preserve the generic element type and track pipeline counts. The narrowing LINQ
operators `Take`, `Skip`, `TakeWhile`, `SkipWhile`, `Distinct` and `OfType` also report their
resulting count when the chain started at `GetElements(...)`, so
`GetElements("Walls").Select(w => new { w.Id }).Take(2).Table()` reads
`Pipeline: [198 → 2 → table]`. Transformations (`Select`, `OrderBy`, …) stay silent, and the
same LINQ calls on a plain `List<T>` do not report.

### WhereParam — string match

```csharp
GetElements("Walls").WhereParam("Fire Rating", "2 hr")
GetElements("Walls").WhereParam("Comments", "!=", "")    // has a comment
```

### WhereParam — numeric

```csharp
GetElements("Structural Columns").WhereParam("Volume", ">", 1.0, "m3")
GetElements("Walls").WhereParam("Unconnected Height", ">=", 2.5, "m")
GetElements("Rooms").WhereParam("Area", "<", 6, "m2")     // 12 small rooms on TestModel
```

⚠ An unplaced room has `Area` = 0 and passes `"<", 6` — filter `"Area", ">", 0` too when you
want only placed rooms. (WC 7, Id 469267, is a real 3.406 m² room and is correctly included.)

### WhereParam — string operators (contains, starts, ends)

```csharp
GetElements("Doors").WhereParam("Type", "starts", "Interior")
GetElements("Walls").WhereParam("Type Name", "contains", "HCB")
```

### WhereParam — by Id

```csharp
GetElements("Walls").WhereParam("Id", 359588)        // the wall with that Id
GetElements("Walls").WhereParam("Id", "359588")      // same — the string form works too
GetElements("Walls").WhereParam("Id", ">", 359590)   // numeric operators work
```

`"Id"` and `"ElementId"` are answered from the element itself, so they need no parameter —
`GetStr("Id")` returns the Id as text and `GetNum("Id")` returns it as a number. A project that
really declares a parameter called `Id` still wins, so nothing is shadowed.

⚠ Before 2026-10-29 this did not work, and it failed **silently**: `GetStr("Id")` fell through to
the C#-property fallback, matched `Element.Id`, converted the `ElementId` to the element's *name*,
and `WhereParam("Id", "359588")` matched nothing — `[9 → 0]`, no error, no warning. `GetNum("Id")`
returned `0.0` for the same reason, so `WhereParam("Id", 359588)` (the int literal) failed too.

### A wrong parameter name now RAISES, it does not return zero

Every method that takes a parameter name — `WhereParam`, `WhereTypeParam`, `GroupByParam`,
`SumParam`, `OrderByParam`, `OrderByParamDesc` — checks the name against the set first:

```csharp
GetElements("Walls").WhereParam("Fire Ratng", "2 hr")
// InvalidOperationException: WhereParam: no parameter named "Fire Ratng" on any of the
// 9 element(s) (Walls). Did you mean "Fire Rating"?

GetElements("Walls").GroupByParam("Nonexistent Param")
// same class of error — NOT a one-row group table with an empty key
```

The distinction matters: `0` and `1 group` are both **answers**, so a typo used to be
indistinguishable from a real empty result. Only a name that *nothing in the set can answer* raises —
a real parameter with no matching rows still returns `0`, and every magic name (`Id`, `ElementId`,
`Level`, `Name`, `Category`, `Type`) and type-level parameter (`Width`, `Type Mark`, `Family`) is
accepted. `GroupByParam("Type", "Volume", "m3")`-style summing checks both names.

### WhereAnyParam

```csharp
// Matches if ANY of the named parameters contains the value
GetElements("Walls").WhereAnyParam(new[]{"Comments","Mark"}, "fire")
```

### WhereTypeParam — filter by type-level parameter

```csharp
GetElements("Walls").WhereTypeParam("Material", "contains", "HCB")
```

### WhereMatches — fuzzy name search

```csharp
GetElements<FamilyInstance>("Doors").WhereMatches("flush")
```

### WhereMaterial / WhereMaterialNot

```csharp
GetElements("Structural Framing").WhereMaterial("Concrete").Table()
GetElements("Structural Framing").WhereMaterialNot("Steel")
```

### WhereCategory — filter by category, several at once

```csharp
GetElements<Element>().WhereCategory("Structural Framing", "Structural Columns", "Floors")
GetElements<Element>().WhereCategory("Doors", "Windows")
```

⚠ **Chained filters AND together, so you cannot OR two categories with `WhereParam`.** `WhereCategory`
is the OR: it keeps an element whose category matches **ANY** of the names given (it is
`params string[]`, so pass as many as you like). Category matching is exactly as lenient as the
`GetElements("Category")` magic string — exact name case-insensitively, the no-space form
(`"StructuralColumns"` ≡ `"Structural Columns"`), or a `BuiltInCategory` substring
(`"OST_StructuralFraming"`).

### Standard C# Where (lambda)

```csharp
GetElements<Wall>()
    .Where(w => w.GetNum("Unconnected Height", "m") > 3.0)
    .Table()
```

---

## 10. Collection: Sorting

```csharp
GetElements<FamilyInstance>("Doors")
    .OrderByParam("Width")
    .Table()

GetElements("Structural Columns")
    .OrderByParamDesc("Volume")
    .Table()
```

Automatically uses numeric sorting for Double/Integer parameters, string sorting otherwise.

---

## 11. Collection: Grouping & Aggregation

### GroupByParam — count per group

```csharp
GetElements("Structural Framing").GroupByParam("Type").Table()
// Group | Count
// Grade Beam | 81
// IntermediateBeams | 145
```

### GroupByParam with sum

```csharp
GetElements("Structural Columns").GroupByParam("Type", "Volume", "m3").Table()
// Group | Count | Total (m³)          ← the Total column carries its unit in the header
// Basement Column | 21 | 3.250
```

⚠ The `Total` column is a `UnitValue` in the requested unit (or the project unit when `unit`
is omitted), so the header reads `Total (m³)` — not the bare `Total (m3)` it used to.

### SumParam

```csharp
GetElements("Structural Framing").SumParam("Volume", "m3")  // exact total in m3 (UnitValue)
GetElements("Rooms").SumParam("Area")                       // project unit (m²) — omitted unit = project unit
```

⚠ Returns the **exact** sum. It used to default to `decimals = 3`, which rounded the value
itself (95.2417 m² came back as 95.242). Pass a third argument only when you deliberately want
a rounded number; round for display with `FormatUnit`/`FormatValueOnly` and an explicit `decimals`.

⚠ `GroupByParam(groupBy, sum, unit)` is **exact too (2026-11-12)**. Its `Total` used to be
`Math.Round(…, 3)` with no way to opt out — the last unconditional rounding in the engine — so
group totals could disagree with `SumParam` (measured on TestModel: **95.241** against **95.2417**).
Both totals are now raw sums. Round at the point of display, not in the quantity.

---

## 12. Collection: Bulk Write

All set operations run in a single transaction. All methods are chainable.

```csharp
GetElements("Walls")
    .WhereParam("Fire Rating", "None")
    .SetParam("Fire Rating", "2 hr")

GetElements("Structural Columns")
    .SetParam("Base Offset", -150, "mm")        // with unit conversion

GetElements("Doors")
    .SetParam("Mark", d => $"D-{d.RoomFrom()}")  // dynamic factory

GetElements("Walls")
    .SetParam("Mark", (w, idx) => $"W{idx+1:D3}") // indexed factory
```

### SetTypeParam — write a TYPE parameter across the collection

```csharp
GetElements("Structural Columns").SetTypeParam("Cost", "30.00")
GetElements("Structural Columns").SetTypeParam("b", 250, "mm")   // with unit conversion
```

⚠ **This does not touch each element — it touches each distinct `ElementType` once.** The collection is
collapsed to unique element types first (`GroupBy(t => t.Id.Value)`), then each type is written, all in
a single transaction. So a selection of 40 columns sharing 3 types produces **3 writes**, not 40, and
the change applies to **every instance of those types in the model** — including ones you did not
select. That is inherent to type parameters, not a bug; use `SetParam` (instance-level) when you mean
only what you selected.

---

## 13. Collection: Revit UI Actions

```csharp
elements.Select()                     // select in UI + zoom
elements.Zoom()                       // zoom to fit
elements.Isolate()                    // temporarily isolate
elements.Hide() / elements.Unhide()   // hide/unhide
elements.Delete()                     // delete all in one transaction
```

---

## 14. Collection: Notebook Export

```csharp
GetElements("Doors").ToNotebook("DoorAnalysis")
// → JSON file + auto-generated Jupyter Notebook, opens in VS Code
```

---

## 15. Numeric & Unit Helpers

### Unit Conversion

```csharp
// Input (human → Revit internal feet)
3.0.InputUnit("m")                    // 9.8425
150.InputUnit("mm")                   // 0.4921

// Output (Revit internal feet → human)
196.85.OutputUnit("m2")              // 18.288…  EXACT — see the warning below
area.OutputUnit("mm", 0)             // 18300     rounded, because you asked
area.OutputUnit("mm", 2)             // 18289.50

// ⚠⚠ OutputUnit CONVERTS; it does not round unless you pass `decimals` (default -1 = exact).
//    Same default on FormatUnit / FormatValueOnly / GetVal / GetStr since 2026-11-12 — pass the
//    decimals when a human will read the value. A converter that silently rounds is a trap: the
//    caller cannot tell a rounded value from an exact one, and every downstream sum inherits it.

// String dimension parser
"50mm".ToMeters()                    // 0.05
"2ft".ToMeters()                     // 0.6096
```

### Formatting

```csharp
value.FormatUnit("m2")               // "18.288… m²"   full precision — no decimals passed
value.FormatUnit("m2", 2)            // "18.29 m²"     explicit rounding
value.FormatValueOnly("m2", 1)       // "18.3"
value.RoundTo("mm")                  // exact conversion — no snap at all
value.RoundTo("mm", 2)               // 2 decimals OF mm — 37.63 mm comes back 37.63
value.RoundTo("mm", 0)               // WHOLE mm — 37.63 mm comes back 38
```

⚠ **`decimals` counts decimals IN THE GIVEN UNIT, and the default is `-1` = no rounding.**
`RoundTo("mm")` used to snap to 0.01 mm (a hidden 2 decimals), not to the nearest millimetre — the
line "round internal value to nearest mm" was simply false and sent callers looking for a rounding
bug. Measured 2026-10-29: `37.63 mm .RoundTo("mm", 2)` → 37.63, `.RoundTo("mm", 0)` → 38. Since
2026-11-12 there is no hidden default: state the precision you mean, or get the exact value.

### Unit Type Resolution

```csharp
UnitExtensions.GetUnitTypeId("m3")   // ForgeTypeId for cubic meters
```

Accepted unit strings: `mm`, `cm`, `m`, `km`, `in`, `ft`, `m2`, `sqm`, `ft2`, `sqft`, `m3`, `cum`, `ft3`, `cuft`, `deg`, `%`, `kg`, `nr`, `no`

### Precision-Aware Comparisons (fuzzy equality)

```csharp
x.IsAlmostEqualTo(y)                 // tolerance 1e-9
x.AlmostZero()                       // |x| < 1e-9
x.IsLessThan(limit) / IsGreaterThan(limit)
x.IsLessThanOrEqual(limit) / IsGreaterThanOrEqual(limit)
x.IsPositive() / IsNegative()
```

⚠ **These are not the raw operators — the tolerance band is excluded.** `IsLessThan` is
`x < limit` **only when the two are not almost equal**; a value inside 1e-9 of the limit is neither
less nor greater, so both return false. `IsLessThanOrEqual` / `IsGreaterThanOrEqual` add the band back
(`x < limit || x.IsAlmostEqualTo(limit)`), which makes them the safe choice for a boundary test —
`IsLessThanOrEqual(2000)` accepts a 2000.0000000001 from unit-conversion noise, `IsLessThan` does not.
`IsPositive` / `IsNegative` likewise mean *outside the band* (`x > tolerance` / `x < -tolerance`), so a
0.0000000001 is neither positive nor negative. All take an optional `tolerance` third argument.

---


---

## 16. Global ScriptApi Methods

These are called directly without a prefix — available in every script.

### Properties

```csharp
Doc           // current Document
UIApp         // current UIApplication
UIDoc         // current UIDocument
ActiveView    // current active View
Selection     // current selected elements
Parameters    // parameters from agent/UI context
```

### Output

```csharp
Println(message)          // print to console
Table(data)               // render list as interactive table
Table(elements)           // render elements (adapts columns to element kind)
BarGraph(data)            // bar chart
PieGraph(data)            // pie chart
LineGraph(data)           // line chart
Show("table", data)       // generic render
```

⚠ **Output order is the order you wrote it (2026-12-15).** The engine records every `Println`/`Print`
and every table/chart in one ordered list (`output_sequence` on the response), and the MCP
summariser replays that list — `Println("before"); x.Table(); Println("after")` comes back as
before → table → after. It used to hoist all text in front of all tables.

⚠ **A statement prints nothing — only the last expression's value is returned, and only when
it has no trailing `;`.** `GetElements("Walls").Count()` returns `198`;
`GetElements("Walls").Count();` and `var w = GetElements("Walls");` produce no output at all
(C# discards a statement's value; a declaration has no value). To show a value from a statement,
use `Println(...)`: `Println(GetElements("Walls").Count());`. `Println(someList)` prints the
list as numbered rows — EXACTLY the same as leaving the expression bare, one item per line:
`Println(GetElements("Walls").Take(3).Select(w => new { w.Id, w.Name }).ToList())` gives
`01 - Id = …, Name = …` / `02 - …` / `03 - …`. It no longer dumps the CLR type name
(`List`1[...]`). Use `.Table()` when you want an interactive grid instead.

⚠ **`.Delete()` that deleted nothing says why (2026-12-15).** Pinned elements, curtain-wall panels
and curtain-wall-hosted instances are skipped, not deleted — by BOTH the single-element
`e.Delete()` and the collection `elements.Delete()`. The single call used to bypass the skip and
delete a pinned text note that the bulk call left alone; the two paths now share the same rule.
Both print a confirmation (`Delete: element <id>('<name>') deleted.` or a skip explanation). When
nothing was deleted the message names the reason and says whether unpinning is the fix — and warns
that some elements (text notes, for one) cannot be pinned or unpinned at all, so `e.Pinned = false`
throws `Element cannot be pinned or unpinned.` for them.

### Element Retrieval

```csharp
GetElement<Wall>("name-or-id")              // single element
GetElements<Wall>()                         // all Walls (typed)
GetElements<FamilyInstance>("Doors")        // typed, door category
GetElements("Walls")                        // untyped
GetElements(BuiltInCategory.OST_Doors)      // by BuiltInCategory
GetMagicNames()                             // all discoverable categories/classes
GetCategories()                             // all Revit categories in doc
```

### Transactions

```csharp
Transact("My Operation", () => { /* modify doc */ });
Transact("With Doc Access", doc => { /* use doc */ });
Regen()                   // regenerate the document (opens the transaction for you)
```

⚠ `Doc.Regenerate()` requires an open transaction — called outside one it throws *"Modification of
the document is forbidden"*, which names neither the method nor the cause. `Regen()` wraps it.
You rarely need it: a committed transaction already regenerates, and `ExportImage` exports after the
model has settled.

⚠⚠ **RAW REVIT API WRITES ARE NOT AUTO-TRANSACTED — AND A FAILED ONE CAN STILL CHANGE THE MODEL.**

The auto-transaction promise covers the Paracore methods (`.SetVal`, `.SetNum`, `.SetParam`,
`.Delete()`, `.Hide()` …). It does NOT cover `Doc.Create.NewFamilyInstance(...)`,
`Wall.Create(...)`, `ElementType.Duplicate(...)`, `ElementTransformUtils.MoveElement(...)` or any
other call straight into the Revit API. Those need your own transaction:

```csharp
Transact("duplicate type", () => { wt.Duplicate("Copy"); });   // ✅
var dup = wt.Duplicate("Copy");                                 // ❌ "outside of transaction"
```

MEASURED (2026-10-29, Revit 2025, on a 12 769-element model): the unwrapped call did not merely
fail. `ElementType.Duplicate` **created the type** (it kept the source name and was unused) and
*then* threw *"Attempt to modify the model outside of transaction"*. Five attempts left five types
behind while every reply said the script had failed. A `TransactionGroup` cannot undo a write that
was never inside a transaction, so the engine now says so explicitly:

```
↩ ROLLED BACK — the writes this script had committed inside a transaction were undone.
⚠ BUT the call that failed ran OUTSIDE any transaction. Revit can apply part of such a
  call and still throw, so THE MODEL MAY HAVE CHANGED. Verify before continuing …
```

Read that sentence as an instruction, not a disclaimer: re-query the thing you were changing. The
same applies to a *successful* raw call — nothing about it is reversible by the envelope.

### Batches — one build stage, stamped and reversible

```csharp
var report = Batch("ESB-v3", "Create walls", () => { /* one stage */ });
ListBatch("ESB-v3").Table()                  // what the stage made, BY THE STAMP
var r = DeleteBatch("ESB-v3");               // DRY RUN — reports the count, deletes nothing
var r2 = DeleteBatch("ESB-v3", confirm: true);   // actually deletes
```

`Batch` is a `TransactionGroup`: the whole stage is ONE undo unit, and every element it creates is
**stamped** with the batch id in ExtensibleStorage — no parameter to add, no project to set up.
The stamp is what makes "redo the walls" possible without redoing the levels. The batch id is the
**spec's** version, not a timestamp.

⚠⚠ **Read the stamp count in the report.** `created 12 … stamped 0` means the stage committed but
nothing carries the id, so `ListBatch` will never find those elements and `DeleteBatch` can never
remove them. The report prints `COMMITTED BUT STAMPED NOTHING` for exactly this case.

⚠ `DeleteBatch` DELETES NOTHING unless you pass `confirm: true`. A count is returned either way, and
Revit refuses some deletions outright (pinned, hosted) — if `carried` and `deleted` disagree, list
the batch again rather than assuming it is gone.

⚠ A batch is **per-DOCUMENT** — the stamp lives in the model file, so a batch built in one file is
invisible in another. Stamp only what the stage itself MADE.

⚠ `Batch` re-throws when the stage body fails (same contract as `Transact`): a stage that threw has
NOT been built, so the script must not carry on as though it had. `DeleteBatch` does NOT throw — it
returns a report. Full recipe: the creation skill on your server, if it has one — `list_skills`
is the authority, and a generalist server may not ship one.

### ⚠⚠ Checkpoints — Mark / RollbackTo, the undo the staged workflow was missing

`Batch` + `DeleteBatch` undo what a stage **created**. They cannot undo a stage that **moved,
re-typed or edited** elements that already existed — a stamp only marks what a stage made. A
checkpoint is a whole-document bookmark that covers both:

```csharp
Mark("stage-3-rooms", "before rooms and tags");   // READ ONLY — snapshots ids + parameter values
// … build the stage, export a view, look at it …
RollbackTo("stage-3-rooms");                      // DRY RUN — reports what it WOULD undo
RollbackTo("stage-3-rooms", confirm: true);       // deletes what was created, restores what changed
Checkpoints()                                     // what exists in THIS document
DropCheckpoint("stage-3-rooms")                   // forget the bookmark; the model is untouched
```

`Mark` snapshots every element id plus every **writable** parameter value (type parameters are
captured on the type, not once per instance). `RollbackTo` then deletes the elements that did not
exist at the mark and writes back the values that changed.

⚠⚠ **DESTRUCTIVE — `confirm: true` is required**, the same contract as `DeleteBatch`. The default is
a dry run that reports the counts and changes nothing.

⚠ The RESTORE runs before the DELETE: `Doc.Delete` cascades (a wall takes its hosted doors), and a
cascade must not run before the values it would otherwise preserve are back.

⚠ **A checkpoint is per-DOCUMENT** (keyed by its path) and lives in the process, not in the model
file — unlike a batch stamp, it does not survive a restart or a re-open. Take the mark in the session
that is about to build.

⚠ It is a snapshot restore, not a Revit undo: it survives any number of intervening transactions and
works across a committed `Batch`, which a transaction group cannot. The report's `Note` line carries
the real numbers — e.g. `12 element(s) restored · 7 created element(s) deleted`.

### Interaction

```csharp
Pick()                        // ask the user to click ONE element; blocks until they do
Pick("Click the short wall by the stair")   // same, with YOUR sentence in Revit's status bar
Print(message)                // alias for Println — the legacy name, kept for compatibility
SetExecutionTimeout(seconds)  // raise the script budget (default 10 s)
```

⚠⚠ **`Pick()` HOLDS REVIT'S UI THREAD UNTIL THE USER ACTS — AND AN AGENT MUST NOT CALL IT.**
(Operator ruling 2026-10-28 — `RETIRED.md` R11/N4.) Nothing else can run in Revit while it is
pending, and on screen the only difference from an ordinary call is a status-bar sentence that
appears **only while the pointer is already over Revit** and repaints on mouse movement. An operator
reading the chat sees nothing, and the call blocks until Esc or the timeout. The old mitigation —
"say what you are about to pick, in chat, first" — was measured and does not work: to be asked, the
operator must already be looking at Revit, and if they are, they have already selected what they
mean.

⚠ **It stays live for HUMANS, which is what it was built for.** A gallery script the operator runs
in Revit may call it, and the desktop app's playlist parameter picker drives the same gRPC path. To
get an element mid-conversation, use the current `Selection`, a `WhereParam` / `WhereCategory`
query, or an id the operator pasted — none of which interrupts anyone. Esc cancels (Revit raises
`OperationCanceledException`).

⚠ `SetExecutionTimeout` — the default budget is **10 seconds** and the clock starts when the script
does, so call it as the FIRST statement, not once the expensive work has already begun.


### UI Actions (on collections, without prefixes)

```csharp
Select(elements)          // select + zoom in Revit
Isolate(elements)         // isolate + zoom
Zoom(elements)            // zoom to fit
```

### Image Export

Render a view to an image file — how a script, or an AI agent driving the REPL, **looks** at what
it built. Returns the path that was actually written.

```csharp
// Active view → returns the file that exists
var shot = ExportImage(@"C:\tmp\current");

// A named view, at 2000 px
var elev = ExportImage(@"C:\tmp\north-elev", "North Elevation", 2000);

// Keep the level/grid tags in the picture (they are suppressed by default)
var tagged = ExportImage(@"C:\tmp\tagged", "Ground Floor", 2000, hideAnnotation: false);
```

⚠ **Use the RETURN value — it is the file that exists, not the path you passed.** Revit appends the
view identity to the base name and may change the extension: asking for `C:\tmp\shot` on the default
3D view writes `C:\tmp\shot - 3D View - {3D}.jpg`. **A 3D or shaded view is written as `.jpg` even
though PNG is requested.**

⚠ **Annotation is suppressed by default** (`hideAnnotation: true`). Revit's export does not clip
annotation to the view, so level heads, grid bubbles and elevation/section marks are drawn wherever
they sit — and because the whole extent is fitted to the page, they **shrink the subject**. A plan
view with elevation markers beside it renders the building into a fraction of the frame. The whole
`CategoryType.Annotation` set is hidden for the export and restored afterwards (no undo entry).

- Pass the path **without** an extension. The directory is created if it does not exist.
- `viewName` omitted ⇒ the **active view**. Matched case-insensitively; view templates are rejected.
- **No `Transact()` needed** — the suppression transaction is opened and rolled back internally, so
  the model and the view are unchanged when this returns.

---

## 17. Complete Fluent Chain Examples

```csharp
// Doors on Level 1, sorted by width
GetElements<FamilyInstance>("Doors")
    .WhereParam("Level", "Level 1")
    .StandardDoor()
    .OrderByParam("Width")
    .Table()

// Concrete framing by type with volume totals
GetElements("Structural Framing")
    .WhereMaterial("Concrete")
    .GroupByParam("Type", "Volume", "m3")
    .Table()

// Find and fix missing fire ratings
GetElements("Walls")
    .WhereParam("Fire Rating", "None")
    .SetParam("Fire Rating", "2 hr")
    .Select()

// Heavy columns
GetElements<FamilyInstance>("Structural Columns")
    .WhereParam("Volume", ">", 1.0, "m3")
    .OrderByParamDesc("Volume")
    .Table()

```

---

## Appendix A — Generated API Index

⚠ **The region below is GENERATED from the engine's C# source — do not edit it by hand.** It is
rebuilt by `paracore/scripts/gen-ext-methods.py` (`--write`), which
`paracore/scripts/gen-engine-docs.py` runs for every copy of this file. See the note at the top of
this document.

<!-- GENERATED:EXT-INDEX:BEGIN -->
⚠ **GENERATED — do not edit this region.** Extracted from `CoreScript.Engine/` by `paracore/scripts/gen-ext-methods.py`.

The extraction is mechanical: it lists what the source declares, so it cannot forget a member. `python scripts/gen-ext-methods.py --write` refreshes it; `--check` fails when it is stale.

### A.1 Extension methods — `this`-receivers

**120 declarations · 88 distinct names · 16 source files.**

Called on an element or a collection: `GetElements("Walls").WhereParam(...)`. The `this` on the first parameter is the test.

#### `Globals/CollectionAggregateExtensions.cs`

| Method | Signature |
| --- | --- |
| `SumParam` | `UnitValue SumParam<T>(this IEnumerable<T> elements, string name, string unit = null, int decimals = -1)` |
| `OrderByParam` | `PipelineEnumerable<T> OrderByParam<T>(this IEnumerable<T> elements, string name)` |
| `OrderByParamDesc` | `PipelineEnumerable<T> OrderByParamDesc<T>(this IEnumerable<T> elements, string name)` |
| `GroupByParam` | `IEnumerable<object> GroupByParam<T>(this IEnumerable<T> elements, string groupBy)` |
| `GroupByParam` | `IEnumerable<object> GroupByParam<T>(this IEnumerable<T> elements, string groupBy, string sum, string unit = "")` |

#### `Globals/CollectionUIExtensions.cs`

| Method | Signature |
| --- | --- |
| `Delete` | `IEnumerable<T> Delete<T>(this IEnumerable<T> elements)` |
| `Select` | `IEnumerable<T> Select<T>(this IEnumerable<T> elements)` |
| `Zoom` | `IEnumerable<T> Zoom<T>(this IEnumerable<T> elements)` |
| `Isolate` | `IEnumerable<T> Isolate<T>(this IEnumerable<T> elements)` |
| `Hide` | `IEnumerable<T> Hide<T>(this IEnumerable<T> elements)` |
| `Unhide` | `IEnumerable<T> Unhide<T>(this IEnumerable<T> elements)` |

#### `Globals/CollectionWriteExtensions.cs`

| Method | Signature |
| --- | --- |
| `SetParam` | `IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, object value)` |
| `SetParam` | `IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, object value, string unit)` |
| `SetParam` | `IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, Func<T, object> valueFactory)` |
| `SetParam` | `IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, Func<T, int, object> valueFactory)` |
| `SetTypeParam` | `IEnumerable<T> SetTypeParam<T>(this IEnumerable<T> elements, string name, object value)` |
| `SetTypeParam` | `IEnumerable<T> SetTypeParam<T>(this IEnumerable<T> elements, string name, object value, string unit)` |

#### `Globals/ElementDiscoveryExtensions.cs`

| Method | Signature |
| --- | --- |
| `BuiltInParams` | `SchemaRows BuiltInParams(this Element e)` |
| `InstanceParams` | `SchemaRows InstanceParams(this Element e)` |
| `TypeParams` | `SchemaRows TypeParams(this Element e)` |
| `CombinedParams` | `SchemaRows CombinedParams(this Element e)` |
| `ParamsDict` | `Dictionary<string, string> ParamsDict(this Element e)` |
| `NativeProperties` | `SchemaRows NativeProperties(this Element e)` |

#### `Globals/ElementDoorExtensions.cs`

| Method | Signature |
| --- | --- |
| `RoomFrom` | `string RoomFrom(this Element e)` |
| `RoomTo` | `string RoomTo(this Element e)` |
| `RoomAccess` | `string RoomAccess(this Element e)` |
| `RoomDestination` | `string RoomDestination(this Element e)` |
| `Handing` | `string Handing(this Element e)` |
| `HingeSide` | `string HingeSide(this Element e)` |
| `FindSwingArc` | `Arc? FindSwingArc(this Element e)` |
| `IsHandFlipped` | `bool IsHandFlipped(this FamilyInstance fi)` |
| `IsFacingFlipped` | `bool IsFacingFlipped(this FamilyInstance fi)` |
| `IsStandardDoor` | `bool IsStandardDoor(this FamilyInstance fi)` |
| `StandardDoor` | `PipelineEnumerable<FamilyInstance> StandardDoor(this IEnumerable<FamilyInstance> elements)` |

#### `Globals/ElementExtensions.cs`

| Method | Signature |
| --- | --- |
| `ReflectionProperties` | `IEnumerable<object> ReflectionProperties(this Element e)` |
| `ReflectionMethods` | `IEnumerable<object> ReflectionMethods(this Element e)` |
| `Matches` | `bool Matches(this Element e, string pattern)` |
| `FamilyName` | `string FamilyName(this Element e)` |
| `Materials` | `IEnumerable<Material> Materials(this Element e)` |
| `MaterialNames` | `IEnumerable<string> MaterialNames(this Element e)` |
| `GetMaterialNames` | `string GetMaterialNames(this Element e)` |
| `ToElement` | `Element ToElement(this long id, Document doc)` |
| `ToElement` | `Element ToElement(this int id, Document doc)` |
| `ToElement` | `Element ToElement(this ElementId id, Document doc)` |
| `WhereParam` | `PipelineEnumerable<T> WhereParam<T>(this IEnumerable<T> elements, string name, string value)` |
| `WhereParam` | `PipelineEnumerable<T> WhereParam<T>(this IEnumerable<T> elements, string name, double value, string unit = "")` |
| `WhereParam` | `PipelineEnumerable<T> WhereParam<T>(this IEnumerable<T> elements, string name, string op, double value, string unit = "")` |
| `WhereParam` | `PipelineEnumerable<T> WhereParam<T>(this IEnumerable<T> elements, string name, string op, string value)` |
| `WhereCategory` | `PipelineEnumerable<T> WhereCategory<T>(this IEnumerable<T> elements, params string[] categories)` |
| `WhereAnyParam` | `PipelineEnumerable<T> WhereAnyParam<T>(this IEnumerable<T> elements, string[] names, string value)` |
| `WhereAnyParam` | `PipelineEnumerable<T> WhereAnyParam<T>(this IEnumerable<T> elements, string[] names, string op, string value)` |
| `WhereTypeParam` | `PipelineEnumerable<T> WhereTypeParam<T>(this IEnumerable<T> elements, string paramName, string op, string value)` |
| `WhereMatches` | `PipelineEnumerable<T> WhereMatches<T>(this IEnumerable<T> elements, string pattern)` |
| `WhereMaterial` | `PipelineEnumerable<T> WhereMaterial<T>(this IEnumerable<T> elements, string materialName)` |
| `WhereMaterialNot` | `PipelineEnumerable<T> WhereMaterialNot<T>(this IEnumerable<T> elements, string materialName)` |

#### `Globals/ElementFaceExtensions.cs`

| Method | Signature |
| --- | --- |
| `FaceRefs` | `FaceRefIndex FaceRefs(this IEnumerable<Element> elements)` |
| `FaceRefs` | `FaceRefIndex FaceRefs(this Document doc)` |
| `SideFaceRefs` | `IReadOnlyList<FaceRef> SideFaceRefs(this Wall wall)` |
| `ChainDim` | `Dimension ChainDim(this View view, string axis, double lineMm, params double[] planeMm)` |
| `ChainDim` | `Dimension ChainDim(this View view, FaceRefIndex faces, string axis, double lineMm, params double[] planeMm)` |

#### `Globals/ElementGeometryExtensions.cs`

| Method | Signature |
| --- | --- |
| `GeometrySummary` | `List<object> GeometrySummary(this Element e)` |
| `GetZSpan` | `(double Bot, double Top) GetZSpan(this Room room)` |

#### `Globals/ElementParamExtensions.cs`

| Method | Signature |
| --- | --- |
| `HasParam` | `bool HasParam(this Element e, string name)` |
| `GetStr` | `UnitText GetStr(this Element e, string name, int decimals = -1)` |
| `GetStr` | `UnitText GetStr(this Element e, string name, string unit, int decimals = -1)` |
| `GetNum` | `UnitValue GetNum(this Element e, string name, int decimals = -1)` |
| `GetInt` | `int GetInt(this Element e, string name)` |
| `GetVal` | `UnitText GetVal(this Element e, string name, int decimals = -1)` |
| `GetVal` | `UnitText GetVal(this Element e, string name, string unit, int decimals = -1)` |
| `GetNum` | `UnitValue GetNum(this Element e, string name, string unit, int decimals = -1)` |
| `GetElementType` | `Element GetElementType(this Element e)` |
| `GetTypeStr` | `string GetTypeStr(this Element e, string name, int decimals = -1)` |
| `GetTypeStr` | `UnitText GetTypeStr(this Element e, string name, string unit, int decimals = -1)` |
| `GetTypeNum` | `double GetTypeNum(this Element e, string name)` |
| `GetTypeNum` | `UnitValue GetTypeNum(this Element e, string name, string unit, int decimals = -1)` |
| `GetTypeInt` | `int GetTypeInt(this Element e, string name)` |
| `GetTypeVal` | `UnitText GetTypeVal(this Element e, string name, int decimals = -1)` |
| `GetTypeVal` | `UnitText GetTypeVal(this Element e, string name, string unit, int decimals = -1)` |

#### `Globals/ElementSwapExtensions.cs`

| Method | Signature |
| --- | --- |
| `SwapSymbol` | `FamilySymbol? SwapSymbol(this FamilyInstance instance, FamilySymbol symbol)` |
| `NewType` | `FamilySymbol NewType(this FamilyInstance instance, string typeName)` |

#### `Globals/ElementTypeWriteGuard.cs`

| Method | Signature |
| --- | --- |
| `IsTypeParameter` | `bool IsTypeParameter(this Parameter p)` |
| `TypeInstanceCount` | `int TypeInstanceCount(this Element e)` |

#### `Globals/ElementUIExtensions.cs`

| Method | Signature |
| --- | --- |
| `Select` | `Element Select(this Element e)` |
| `Zoom` | `Element Zoom(this Element e)` |
| `Isolate` | `Element Isolate(this Element e)` |
| `Delete` | `Element Delete(this Element e)` |
| `Hide` | `Element Hide(this Element e)` |
| `Unhide` | `Element Unhide(this Element e)` |

#### `Globals/ElementWriteExtensions.cs`

| Method | Signature |
| --- | --- |
| `SetNum` | `void SetNum(this Element e, string name, double value, string unit)` |
| `SetVal` | `void SetVal(this Element e, string name, object value)` |
| `SetVal` | `void SetVal(this Element e, string name, object value, string unit)` |
| `SetTypeVal` | `void SetTypeVal(this Element e, string name, object value)` |
| `SetTypeVal` | `void SetTypeVal(this Element e, string name, object value, string unit)` |
| `SetTypeNum` | `void SetTypeNum(this Element e, string name, double value, string unit)` |

#### `Globals/NotebookExtensions.cs`

| Method | Signature |
| --- | --- |
| `ToNotebook` | `IEnumerable<T> ToNotebook<T>(this IEnumerable<T> elements, string notebookName = "Paracore_Analysis")` |

#### `Globals/UnitExtensions.cs`

| Method | Signature |
| --- | --- |
| `InputUnit` | `double InputUnit(this double value, string unit)` |
| `InputUnit` | `double InputUnit(this int value, string unit)` |
| `InputUnit` | `double InputUnit(this decimal value, string unit)` |
| `OutputUnit` | `double OutputUnit(this double value, string unit, int decimals = -1)` |
| `OutputUnit` | `double OutputUnit(this int value, string unit, int decimals = -1)` |
| `OutputUnit` | `double OutputUnit(this decimal value, string unit, int decimals = -1)` |
| `IsAlmostEqualTo` | `bool IsAlmostEqualTo(this double value, double other, double tolerance = 1e-9)` |
| `AlmostZero` | `bool AlmostZero(this double value, double tolerance = 1e-9)` |
| `IsLessThan` | `bool IsLessThan(this double value, double limit, double tolerance = 1e-9)` |
| `IsGreaterThan` | `bool IsGreaterThan(this double value, double limit, double tolerance = 1e-9)` |
| `IsLessThanOrEqual` | `bool IsLessThanOrEqual(this double value, double limit, double tolerance = 1e-9)` |
| `IsGreaterThanOrEqual` | `bool IsGreaterThanOrEqual(this double value, double limit, double tolerance = 1e-9)` |
| `IsPositive` | `bool IsPositive(this double value, double tolerance = 1e-9)` |
| `IsNegative` | `bool IsNegative(this double value, double tolerance = 1e-9)` |
| `RoundTo` | `double RoundTo(this double value, string unit, int decimals = -1)` |
| `FormatUnit` | `string FormatUnit(this double value, string unit, int decimals = -1)` |
| `FormatValueOnly` | `string FormatValueOnly(this double value, string unit, int decimals = -1)` |
| `ToMeters` | `double ToMeters(this string value)` |

#### `Globals/VisualizationExtensions.cs`

| Method | Signature |
| --- | --- |
| `Peek` | `Element Peek(this Element e)` |
| `Peek` | `IEnumerable<Element> Peek(this IEnumerable<Element> data)` |
| `Show` | `IEnumerable<T> Show<T>(this IEnumerable<T> data)` |
| `Table` | `IEnumerable<T> Table<T>(this IEnumerable<T> data)` |
| `BarGraph` | `IEnumerable<T> BarGraph<T>(this IEnumerable<T> data)` |
| `PieGraph` | `IEnumerable<T> PieGraph<T>(this IEnumerable<T> data)` |
| `LineGraph` | `IEnumerable<T> LineGraph<T>(this IEnumerable<T> data)` |

### A.2 Global `ScriptApi` surface — no prefix

**78 members · 63 distinct names · 7 source files.**

Called bare, without a receiver: `Doc`, `GetElements<Wall>()`, `Transact(...)`. ⚠ These are NOT extension methods — the `this` test does not see them, which is why this half of the reference used to drift on its own.

#### `Globals/ScriptApi.Batch.cs`

| Member | Signature |
| --- | --- |
| `Batch` | `BatchReport Batch(string batchId, Action body)` |
| `Batch` | `BatchReport Batch(string batchId, Action<Document> body)` |
| `Batch` | `BatchReport Batch(string batchId, string stageName, Action body)` |
| `StampBatch` | `int StampBatch(string batchId, IEnumerable<ElementId> ids)` |
| `GetBatchId` | `string GetBatchId(Element element)` |
| `GetBatchId` | `string GetBatchId(ElementId id)` |
| `ListBatch` | `IReadOnlyList<BatchElement> ListBatch(string batchId)` |
| `DeleteBatch` | `BatchReport DeleteBatch(string batchId, bool confirm = false)` |

#### `Globals/ScriptApi.Checkpoints.cs`

| Member | Signature |
| --- | --- |
| `Mark` | `Checkpoint Mark(string name, string note = "")` |
| `Checkpoints` | `IReadOnlyList<Checkpoint> Checkpoints()` |
| `DropCheckpoint` | `bool DropCheckpoint(string name)` |
| `RollbackTo` | `BatchReport RollbackTo(string name, bool confirm = false)` |

#### `Globals/ScriptApi.Families.cs`

| Member | Signature |
| --- | --- |
| `Roots` | `IReadOnlyList<string> Roots` |
| `Find` | `string[] Find(string? pattern = null, int max = 60)` |
| `Load` | `Family Load(string path)` |
| `Symbol` | `FamilySymbol Symbol(Family family, string? typeName = null)` |
| `Resolve` | `string Resolve(string path)` |

#### `Globals/ScriptApi.FamilyDocs.cs`

| Member | Signature |
| --- | --- |
| `Open` | `Document Open(string path)` |
| `Save` | `void Save(Document familyDoc)` |
| `SaveAs` | `void SaveAs(Document familyDoc, string path)` |

#### `Globals/ScriptApi.Files.cs`

| Member | Signature |
| --- | --- |
| `Root` | `string Root` |
| `Roots` | `IReadOnlyList<string> Roots` |
| `DefaultRoot` | `string DefaultRoot` |
| `Resolve` | `string Resolve(string path)` |
| `ResolveIn` | `string ResolveIn(string path, IReadOnlyList<string> roots, bool confine = true)` |
| `ResolveIn` | `string ResolveIn(string path, string root, bool confine = true)` |
| `Exists` | `bool Exists(string path)` |
| `Size` | `long Size(string path)` |
| `ModifiedUtc` | `DateTime ModifiedUtc(string path)` |
| `ReadText` | `string ReadText(string path)` |
| `ReadLines` | `string[] ReadLines(string path)` |
| `ReadBytes` | `byte[] ReadBytes(string path)` |
| `WriteText` | `string WriteText(string path, string text)` |
| `AppendText` | `string AppendText(string path, string text)` |
| `WriteLines` | `string WriteLines(string path, IEnumerable<string> lines)` |
| `WriteBytes` | `string WriteBytes(string path, byte[] bytes)` |
| `List` | `string[] List(string? directory = null, string pattern = "*")` |
| `Dirs` | `string[] Dirs(string? directory = null)` |
| `CreateDirectory` | `string CreateDirectory(string path)` |
| `Copy` | `string Copy(string from, string to, bool overwrite = false)` |
| `Move` | `string Move(string from, string to)` |
| `Delete` | `void Delete(string path)` |
| `DeleteDirectory` | `void DeleteDirectory(string path)` |

#### `Globals/ScriptApi.ViewExport.cs`

| Member | Signature |
| --- | --- |
| `ExportImage` | `string ExportImage(string path, string? viewName = null, int pixelSize = 1200, bool hideAnnotation = true)` |
| `ExportView` | `string ExportView(string path, int pixelSize = 1200, bool hideAnnotation = true, string? kind = null, string? viewName = null, object? viewId = null)` |

#### `Globals/ScriptApi.cs`

| Member | Signature |
| --- | --- |
| `UIApp` | `UIApplication UIApp` |
| `UIDoc` | `UIDocument UIDoc` |
| `Doc` | `Document Doc` |
| `ActiveView` | `View ActiveView` |
| `Selection` | `List<Element> Selection` |
| `Pick` | `Element Pick(string prompt = "")` |
| `Parameters` | `Dictionary<string, object> Parameters` |
| `Println` | `void Println(string message)` |
| `Println` | `void Println(object message)` |
| `Println` | `void Println()` |
| `Print` | `void Print(string message)` |
| `Print` | `void Print(object message)` |
| `Transact` | `TxReport Transact(string name, Action<Document> action)` |
| `Transact` | `TxReport Transact(string name, Action action)` |
| `Regen` | `void Regen()` |
| `Show` | `void Show(string type, object data)` |
| `Table` | `void Table(object data)` |
| `Table` | `void Table(IEnumerable<Element> elements)` |
| `Select` | `void Select(IEnumerable<Element> elements)` |
| `Isolate` | `void Isolate(IEnumerable<Element> elements)` |
| `Zoom` | `void Zoom(IEnumerable<Element> elements)` |
| `BarGraph` | `void BarGraph(object data)` |
| `PieGraph` | `void PieGraph(object data)` |
| `LineGraph` | `void LineGraph(object data)` |
| `SetExecutionTimeout` | `void SetExecutionTimeout(int seconds)` |
| `GetElement` | `T? GetElement<T>(string identity) where T : Element` |
| `GetElement` | `Element? GetElement(string identity)` |
| `GetElements` | `PipelineEnumerable<T> GetElements<T>() where T : Element` |
| `GetElements` | `PipelineEnumerable<T> GetElements<T>(string categoryName) where T : Element` |
| `GetElements` | `PipelineEnumerable<Element> GetElements(BuiltInCategory category)` |
| `GetElements` | `PipelineEnumerable<Element> GetElements(string categoryOrClass)` |
| `GetMagicNames` | `List<string> GetMagicNames()` |
| `GetCategories` | `List<string> GetCategories()` |
<!-- GENERATED:EXT-INDEX:END -->
