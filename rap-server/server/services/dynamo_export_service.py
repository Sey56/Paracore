"""Backend bridge to the product-owned Dynamo export helpers in CoreScript.Engine.

Revision 2026-11-24 (operator ruling): export MUST work with Revit closed.

Export compiles pure .NET and builds graph JSON. It never reads a Revit document, so
the previous route — build a driver script and send it to Revit over ExecuteScript —
was a false dependency that made the whole feature unusable outside Revit. The call
now goes to the DESKTOP SIDECAR (`BuildDynamoExport`), which runs the same engine
code in-process. Revit does not have to be running, and the gallery-script
acceptance decisions (is this script exportable?) are made there, in the product's
own parser, not by Revit.

⚠ The version is the USER'S choice. With Revit closed there is no connected year to
   read, so the modal's dropdown decides both the target Dynamo engine and the
   `%APPDATA%\\Dynamo\\Dynamo Revit\\<data folder>` write path. Those folders exist on
   disk for every installed Dynamo version whether or not that Revit is running.

The Python side still contains no parser or compiler logic. The single
implementation lives in the engine and is shared with the gallery harness.
"""

import base64
import hashlib
import logging
import os
from typing import Any, Dict, List, Optional

import grpc_client
from utils import resolve_script_path

# 4.9.0 ships exactly two export kinds: Methods and Graph.
# Standalone Params and DesignTables were retired; the engine's Params parser stays
# internal to Graph's script reader, not a user-facing export kind.
SUPPORTED_KINDS = ("Methods", "Graph")

# Revit hosts Dynamo, so the Revit year decides both the engine version written
# into pkg.json and the user-data folder Dynamo actually scans for packages.
# The folders are measured on this machine: Revit 2025 -> Dynamo 3.3 / "3.3",
# Revit 2027 -> Dynamo 4.0 / "27.0". Revit 2026 ships Dynamo 3.4.1 (Autodesk's
# 2026 What's New), so its data folder is "3.4"; it is not installed here.
REVIT_TARGETS = {
    "2025": {"dynamo_version": "3.3", "data_folder": "3.3"},
    "2026": {"dynamo_version": "3.4", "data_folder": "3.4"},
    "2027": {"dynamo_version": "4.0", "data_folder": "27.0"},
}


def _find_scripts_folder(project_path: str) -> str:
    candidates = [os.path.join(project_path, "Scripts")]
    if not os.path.isdir(project_path):
        candidates.insert(0, os.path.dirname(project_path))
    for candidate in candidates:
        if os.path.isdir(candidate):
            return candidate
    raise FileNotFoundError(f"Scripts folder not found for {project_path}")


def _resolve_sources(project_path: str, export_kind: str) -> Dict[str, str]:
    scripts_dir = _find_scripts_folder(project_path)
    files = [
        os.path.join(scripts_dir, name)
        for name in os.listdir(scripts_dir)
        if name.lower().endswith(".cs")
    ]
    if not files:
        raise FileNotFoundError(f"No .cs files in {scripts_dir}")

    preferred = [f for f in files if os.path.splitext(os.path.basename(f))[0] ==
                 os.path.basename(project_path.rstrip("\\/"))]

    source = preferred[0] if preferred else files[0]
    return {"SourceParamsFile": "", "SourceScriptFile": source}


def _normalize_revit_year(value: Any) -> Optional[str]:
    """Accept both marketing years and build-style Revit version numbers."""
    raw = str(value or "").strip()
    if not raw:
        return None
    if raw in REVIT_TARGETS:
        return raw
    major = raw.split(".")[0]
    short_to_year = {"25": "2025", "26": "2026", "27": "2027"}
    return short_to_year.get(major)


def _apply_revit_target(payload: Dict[str, Any], kind: str) -> None:
    """Resolve the Revit year chosen in the modal into engine version + output path.

    ⚠ This runs whether or not Revit is open. The dropdown is the source of truth;
    nothing here asks Revit what version is running.
    """
    year = _normalize_revit_year(payload.get("revitYear"))
    if not year:
        return
    target = REVIT_TARGETS[year]
    payload["revitYear"] = year
    # The target Dynamo version (3.3 / 3.4 / 4.0) goes into manifest metadata for
    # both export kinds. The .dyn workspace format is always 3.3 (see engine); the
    # version recorded here is the TARGET Dynamo engine, not the workspace format.
    payload["dynamoVersion"] = target["dynamo_version"]
    if not str(payload.get("outputFolder") or "").strip():
        appdata = os.environ.get("APPDATA") or os.path.join(
            os.path.expanduser("~"), "AppData", "Roaming")
        root = os.path.normpath(
            os.path.join(appdata, "Dynamo", "Dynamo Revit", target["data_folder"]))
        # Methods must land in a folder Dynamo scans as a PACKAGE ROOT;
        # Graph wants the conventional graphs/Paracore subfolder.
        payload["outputFolder"] = (
            root if kind == "Methods" else os.path.join(root, "graphs", "Paracore")
        )


def export_dynamo(payload: Dict[str, Any]) -> Dict[str, Any]:
    kind = str(payload.get("exportKind") or "Methods").strip()
    if kind not in SUPPORTED_KINDS:
        raise ValueError(f"Unsupported exportKind '{kind}'. Supported: {', '.join(SUPPORTED_KINDS)}")

    _apply_revit_target(payload, kind)

    script_path = str(payload.get("scriptPath") or "").strip()
    if not script_path:
        raise ValueError("scriptPath is required")

    project_path = resolve_script_path(script_path)
    sources = _resolve_sources(project_path, kind)

    dry_run = payload.get("dryRun", True)
    response = grpc_client.build_dynamo_export(
        export_kind=kind,
        script_file=sources.get("SourceScriptFile") or "",
        output_folder=str(payload.get("outputFolder") or ""),
        dynamo_version=str(payload.get("dynamoVersion") or ""),
        class_prefix=str(payload.get("classPrefix") or ""),
        node_class_name=str(payload.get("nodeClassName") or ""),
        assembly_name=str(payload.get("assemblyName") or ""),
        package_name=str(payload.get("packageName") or ""),
        graph_name=str(payload.get("graphName") or ""),
        params_file=sources.get("SourceParamsFile") or "",
        write_files=dry_run is False,
        overwrite_existing=bool(payload.get("overwriteExisting")),
    )

    envelope = {
        "export_kind": kind,
        "revit_year": str(payload.get("revitYear") or ""),
        "dynamo_version": str(payload.get("dynamoVersion") or ""),
        "output_folder": str(payload.get("outputFolder") or ""),
        "dry_run": bool(dry_run),
    }

    if response.get("unavailable"):
        # The sidecar could not be reached at all, or it predates the export RPC.
        # ⚠ Do NOT say "open Revit": that is the message this change removes.
        return {
            "is_success": False,
            **envelope,
            "report": [],
            "artifacts": [],
            "contract_sha256": "",
            "error_message": response.get("error_message") or "Paracore desktop service is unavailable.",
        }

    result = response.get("result") or {}

    if not response.get("is_success") or not result.get("Success"):
        error = (result.get("ErrorMessage")
                 or response.get("error_message")
                 or "Dynamo export failed")
        return {
            "is_success": False,
            **envelope,
            "report": result.get("Report", []),
            "artifacts": [],
            "contract_sha256": "",
            "error_message": error,
        }

    package_dir = result.get("PackageDir") or ""
    artifacts: List[Dict[str, Any]] = []
    for artifact in result.get("Artifacts", []):
        relative = artifact.get("RelativePath") or ""
        encoded = artifact.get("Bytes") or ""
        data = base64.b64decode(encoded)
        target = os.path.join(package_dir, relative) if package_dir else relative
        if dry_run is False:
            parent = os.path.dirname(target)
            if parent and not os.path.isdir(parent):
                os.makedirs(parent, exist_ok=True)
            try:
                with open(target, "wb") as handle:
                    handle.write(data)
            except PermissionError as exc:
                raise RuntimeError(
                    "Cannot replace '" + target + "': the file is locked by Revit. "
                    "Dynamo for Revit loads package DLLs inside Revit.exe, so closing the Dynamo "
                    "window is not enough. Close Revit completely and export again, or use a "
                    "different package name / output folder."
                ) from exc
        artifacts.append({
            "path": target,
            "sha256": hashlib.sha256(data).hexdigest(),
            "bytes": len(data),
        })

    return {
        "is_success": True,
        **envelope,
        "report": result.get("Report", []),
        "artifacts": artifacts,
        "contract_sha256": result.get("ContractSha256") or "",
        "error_message": "",
    }
