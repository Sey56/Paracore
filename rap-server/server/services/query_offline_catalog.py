"""Offline metadata for the Visual Query Builder.

The Builder is a *design-time* tool: it lets the user compose a query and
generate C# without needing a live Revit document. Only the category and
parameter lists come from Revit (over gRPC). When Revit is closed those two
lookups fail, and the Builder used to disable itself entirely.

This module supplies a fallback so the Builder stays usable offline:

1. A static catalog of the common categories and their most-used built-in
   parameters. These are stable Revit built-ins (Name, Mark, Comments, ...)
   whose BuiltInParameter enum names do not change between Revit versions.
2. A small on-disk cache of the last successful response from Revit, so when
   Revit *was* connected the offline view matches exactly what the user saw.

The static data mirrors the shape the add-in's ``GetCategoryParameters``
returns (see ``Paracore.Addin/Handlers/ContextHandler.cs``) so the generated
code is identical whether the list came from Revit or from this fallback.

Built-in parameters are identified by enum name only (``builtin_name``) with
``builtin_id`` left ``None``: the code generator prefers
``BuiltInParameter.{name}`` and only falls back to the numeric id when the
name is missing, so a guessed id would be worse than no id.
"""
from __future__ import annotations

import json
import os
import time
from typing import Any, Dict, List, Optional

# ---------------------------------------------------------------------------
# Static catalog
# ---------------------------------------------------------------------------

# Common categories offered by the Builder (mirrors COMMON_CATEGORIES in
# rap-web/src/features/automation/components/VisualQueryBuilder/components/CategorySelector.tsx).
COMMON_CATEGORIES: List[Dict[str, str]] = [
    {"id": "OST_Walls", "label": "Walls"},
    {"id": "OST_Doors", "label": "Doors"},
    {"id": "OST_Windows", "label": "Windows"},
    {"id": "OST_Rooms", "label": "Rooms"},
    {"id": "OST_Furniture", "label": "Furniture"},
    {"id": "OST_Sheets", "label": "Sheets"},
    {"id": "OST_Views", "label": "Views"},
    {"id": "OST_Levels", "label": "Levels"},
    {"id": "OST_Floors", "label": "Floors"},
    {"id": "OST_Columns", "label": "Columns"},
    {"id": "OST_StructuralColumns", "label": "Structural Columns"},
    {"id": "OST_StructuralFraming", "label": "Structural Framing (Beams)"},
    {"id": "OST_StructuralFoundation", "label": "Foundations"},
    {"id": "OST_Ceilings", "label": "Ceilings"},
    {"id": "OST_Roofs", "label": "Roofs"},
    {"id": "OST_GenericModel", "label": "Generic Models"},
    {"id": "OST_MechanicalEquipment", "label": "Mechanical Equipment"},
    {"id": "OST_DuctCurves", "label": "Ducts"},
    {"id": "OST_PipeCurves", "label": "Pipes"},
    {"id": "OST_CableTray", "label": "Cable Trays"},
    {"id": "OST_Conduit", "label": "Conduits"},
    {"id": "OST_LightingFixtures", "label": "Lighting Fixtures"},
    {"id": "OST_ElectricalEquipment", "label": "Electrical Equipment"},
    {"id": "OST_PlumbingFixtures", "label": "Plumbing Fixtures"},
]


def _param(
    name: str,
    storage: str,
    builtin_name: Optional[str] = None,
    revit_element_type: Optional[str] = None,
    is_type: bool = False,
) -> Dict[str, Any]:
    """Build one parameter row in the same shape grpc_client emits."""
    is_builtin = builtin_name is not None
    display = f"{name} [{storage}][{'Type' if is_type else 'Instance'}]"
    if builtin_name:
        display += f"[{builtin_name}]"
    return {
        "name": name,
        "displayName": display,
        "storage_type": storage,
        "is_builtin": is_builtin,
        "builtin_id": None,
        "builtin_name": builtin_name,
        "revit_element_type": revit_element_type,
        "spec_type_id": "",
        "is_type": is_type,
    }


# Built-in parameters shared by essentially every element category.
_COMMON_INSTANCE_PARAMS: List[Dict[str, Any]] = [
    _param("Comments", "String", "ALL_MODEL_INSTANCE_COMMENTS"),
    _param("Mark", "String", "ALL_MODEL_MARK"),
]

# Type-level built-ins present on loadable families and system types alike.
_COMMON_TYPE_PARAMS: List[Dict[str, Any]] = [
    _param("Type Comments", "String", "ALL_MODEL_TYPE_COMMENTS", is_type=True),
]

# Category-specific built-ins that are safe and commonly filtered on.
_EXTRA_CATEGORY_PARAMS: Dict[str, List[Dict[str, Any]]] = {
    "OST_Walls": [
        _param("Base Constraint", "ElementId", "WALL_BASE_CONSTRAINT", "Level"),
        _param("Top Constraint", "ElementId", "WALL_HEIGHT_TYPE", "Level"),
        _param("Unconnected Height", "Double", "WALL_USER_HEIGHT_PARAM"),
    ],
    "OST_Doors": [
        _param("Level", "ElementId", "INSTANCE_LEVEL_PARAM", "Level"),
    ],
    "OST_Windows": [
        _param("Level", "ElementId", "INSTANCE_LEVEL_PARAM", "Level"),
    ],
    "OST_Rooms": [
        _param("Number", "String", "ROOM_NUMBER_TEXT"),
        _param("Level", "ElementId", "INSTANCE_LEVEL_PARAM", "Level"),
    ],
    "OST_Floors": [
        _param("Level", "ElementId", "INSTANCE_LEVEL_PARAM", "Level"),
    ],
    "OST_Levels": [
        _param("Elevation", "Double", "LEVEL_ELEV"),
    ],
    "OST_Views": [
        _param("View Name", "String", "VIEW_NAME"),
    ],
    "OST_Sheets": [
        _param("Sheet Number", "String", "SHEET_NUMBER"),
        _param("Sheet Name", "String", "SHEET_NAME"),
    ],
}


def static_parameters(category_name: str) -> List[Dict[str, Any]]:
    """Return the offline parameter list for a category.

    Common instance + type built-ins come first, then any category-specific
    built-ins. Rows are de-duplicated by name.
    """
    rows: List[Dict[str, Any]] = []
    seen: set[str] = set()
    for row in _COMMON_INSTANCE_PARAMS + _EXTRA_CATEGORY_PARAMS.get(category_name, []) + _COMMON_TYPE_PARAMS:
        if row["name"] in seen:
            continue
        seen.add(row["name"])
        rows.append(dict(row))
    return rows


def static_categories() -> List[Dict[str, str]]:
    return [dict(c) for c in COMMON_CATEGORIES]


# ---------------------------------------------------------------------------
# Last-good disk cache (so offline matches what the user last saw in Revit)
# ---------------------------------------------------------------------------

_CACHE_TTL_SECONDS = 60 * 60 * 24 * 7  # 7 days


def _cache_path() -> str:
    base = os.environ.get("PARACORE_CACHE_DIR")
    if not base:
        base = os.path.join(os.path.expanduser("~"), ".paracore", "cache")
    return os.path.join(base, "query_builder_catalog.json")


def _load_cache() -> Dict[str, Any]:
    try:
        with open(_cache_path(), "r", encoding="utf-8") as f:
            data = json.load(f)
        if isinstance(data, dict):
            return data
    except Exception:
        pass
    return {}


def _save_cache(data: Dict[str, Any]) -> None:
    try:
        path = _cache_path()
        os.makedirs(os.path.dirname(path), exist_ok=True)
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f)
        os.replace(tmp, path)
    except Exception:
        pass


def remember_categories(categories: List[Dict[str, str]]) -> None:
    if not categories:
        return
    cache = _load_cache()
    cache["categories"] = categories
    cache["categories_ts"] = time.time()
    _save_cache(cache)


def remember_parameters(category_name: str, parameters: List[Dict[str, Any]]) -> None:
    if not parameters:
        return
    cache = _load_cache()
    params = cache.setdefault("parameters", {})
    params[category_name] = parameters
    cache["parameters_ts"] = time.time()
    _save_cache(cache)


def cached_categories() -> List[Dict[str, str]]:
    cache = _load_cache()
    ts = cache.get("categories_ts", 0)
    if time.time() - ts > _CACHE_TTL_SECONDS:
        return []
    return list(cache.get("categories", []))


def cached_parameters(category_name: str) -> List[Dict[str, Any]]:
    cache = _load_cache()
    ts = cache.get("parameters_ts", 0)
    if time.time() - ts > _CACHE_TTL_SECONDS:
        return []
    return list(cache.get("parameters", {}).get(category_name, []))


def offline_parameters(category_name: str) -> List[Dict[str, Any]]:
    """Best offline answer: last-seen Revit list, else the static catalog."""
    return cached_parameters(category_name) or static_parameters(category_name)


def offline_categories() -> List[Dict[str, str]]:
    """Best offline answer: last-seen Revit list, else the static catalog."""
    return cached_categories() or static_categories()
