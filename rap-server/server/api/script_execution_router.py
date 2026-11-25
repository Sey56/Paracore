from typing import Optional, List
from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.responses import JSONResponse
from sqlalchemy.orm import Session
from auth import CurrentUser, get_current_user, get_optional_current_user
from database_config import get_db
from pydantic import BaseModel
from services import execution_service

router = APIRouter()

class PickObjectRequest(BaseModel):
    selection_type: str
    category_filter: Optional[str] = None
    multi_select: bool = False

@router.post("/api/pick-object", tags=["Script Execution"])
async def pick_object_endpoint(request: PickObjectRequest):
    return await execution_service.pick_object_logic(request.selection_type, request.category_filter, request.multi_select)

@router.post("/run-script", tags=["Script Execution"])
async def run_script(
    request: Request,
    current_user: CurrentUser = Depends(get_optional_current_user),
    db: Session = Depends(get_db)
):
    data = await request.json()
    # Prefer explicit license_tier from the frontend over the auth-derived
    # fallback — get_optional_current_user silently returns id=0 (free) when
    # token validation fails transiently.
    license_tier = data.get("license_tier")
    if not license_tier:
        license_tier = "enterprise" if current_user.id != 0 else "free"
    response_data = await execution_service.run_script_logic(
        path=data.get("path"),
        parameters=data.get("parameters"),
        source_folder=data.get("source_folder"),
        source_team_source=data.get("source_team_source"),
        thread_id=data.get("thread_id"),
        current_user_id=current_user.id,
        active_team=current_user.activeTeam,
        active_role=current_user.activeRole,
        license_tier=license_tier,
        language=data.get("language") or "csharp",
        db=db
    )
    return JSONResponse(content=response_data)

@router.post("/api/select-elements", tags=["Script Execution"])
async def select_elements_endpoint(request: Request):
    data = await request.json()
    element_ids = data.get("element_ids")
    if not isinstance(element_ids, list):
        raise HTTPException(status_code=400, detail="element_ids must be a list of integers.")
    element_ids = [int(eid) for eid in element_ids]
    response = await execution_service.select_elements_logic(element_ids)
    return JSONResponse(content=response)

class UpdateElementParameterRequestModel(BaseModel):
    element_id: int
    parameter_name: str
    new_value_string: str
    unit: Optional[str] = None

class BatchUpdateElementParametersRequestModel(BaseModel):
    updates: list

@router.post("/api/update-element-parameter", tags=["Script Execution"])
async def update_element_parameter_endpoint(request: UpdateElementParameterRequestModel):
    response = await execution_service.update_element_parameter_logic(
        request.element_id, request.parameter_name, request.new_value_string, request.unit
    )
    return JSONResponse(content=response)

@router.post("/api/batch-update-element-parameters", tags=["Script Execution"])
async def batch_update_element_parameters_endpoint(request: BatchUpdateElementParametersRequestModel):
    response = await execution_service.batch_update_element_parameters_logic(request.updates)
    return JSONResponse(content=response)

class ReplRequestModel(BaseModel):
    code: str
    session_id: str
    license_tier: Optional[str] = None
    source: Optional[str] = None
    # Optional gRPC deadline override (seconds). Omitted → execution_service's
    # REPL_TIMEOUT_SECONDS, which is sized for a full takeoff (~280 s measured).
    timeout: Optional[float] = None
    language: Optional[str] = "csharp"

@router.post("/api/repl", tags=["Script Execution"])
async def execute_repl_endpoint(
    request: ReplRequestModel,
    current_user: CurrentUser = Depends(get_optional_current_user)
):
    # Derive tier: if frontend sent it, use it; otherwise derive from auth token
    tier = request.license_tier
    if not tier:
        tier = "enterprise" if current_user.id != 0 else "free"
    response = await execution_service.execute_repl_logic(
        request.code, request.session_id, tier, request.source, request.timeout, request.language
    )
    return JSONResponse(content=response)

class ReplCompletionRequestModel(BaseModel):
    code: str
    caret_offset: int
    session_id: Optional[str] = None

@router.post("/api/repl/completions", tags=["Script Execution"])
async def repl_completions_endpoint(request: ReplCompletionRequestModel):
    """
    REPL IntelliSense. Read-only and side-effect free — safe to call on every keystroke.
    Always returns 200 with an `items` list (possibly empty) so the editor never has to
    handle an error path while the user is typing.
    """
    response = await execution_service.get_repl_completions_logic(
        request.code, request.caret_offset, request.session_id or "global"
    )
    return JSONResponse(content=response)

class ReplDiagnosticsRequestModel(BaseModel):
    code: str
    session_id: Optional[str] = None

@router.post("/api/repl/diagnostics", tags=["Script Execution"])
async def repl_diagnostics_endpoint(request: ReplDiagnosticsRequestModel):
    """
    REPL diagnostics (the red squiggles). Read-only and side-effect free. Always returns
    200 with an `items` list (possibly empty) so a failed compile clears the squiggles
    instead of surfacing an error while the user is typing.
    """
    response = await execution_service.get_repl_diagnostics_logic(
        request.code, request.session_id or "global"
    )
    return JSONResponse(content=response)

class ReplHoverRequestModel(BaseModel):
    code: str
    caret_offset: int
    session_id: Optional[str] = None

@router.post("/api/repl/hover", tags=["Script Execution"])
async def repl_hover_endpoint(request: ReplHoverRequestModel):
    """
    REPL symbol hover. Read-only and side-effect free. Always returns 200 with `info`
    possibly null — "no symbol under the caret" is an ordinary answer (the mouse is over
    whitespace), not an error the editor should have to handle.
    """
    response = await execution_service.get_repl_hover_logic(
        request.code, request.caret_offset, request.session_id or "global"
    )
    return JSONResponse(content=response)
