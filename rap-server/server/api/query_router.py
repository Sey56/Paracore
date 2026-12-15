import logging
from fastapi import APIRouter, HTTPException
from pydantic import BaseModel
from typing import List, Dict, Any, Optional, Union, Literal
import traceback
from grpc_client import get_model_categories
from services import query_service, script_service, query_offline_catalog
from services.query_to_watchdog import generate_watchdog_script

logger = logging.getLogger(__name__)

router = APIRouter(prefix="/api/query", tags=["Query Builder"])

class QueryRule(BaseModel):
    type: Literal["rule"] = "rule"
    name: str
    storage_type: str
    operator: str
    value: Any
    unit: Optional[str] = None
    is_builtin: bool = False
    builtin_id: Optional[int] = None
    builtin_name: Optional[str] = None
    revit_element_type: Optional[str] = None
    spec_type_id: Optional[str] = None
    is_type: bool = False

class QueryGroup(BaseModel):
    type: Literal["group"] = "group"
    combinator: Literal["AND", "OR"] = "AND"
    children: List[Union[QueryRule, "QueryGroup"]]

QueryGroup.model_rebuild()

class GenerateQueryRequest(BaseModel):
    category_name: str
    root_group: QueryGroup
    selected_columns: Optional[List[QueryRule]] = None
    scope: str = "project"
    is_watchdog: bool = False
    name: Optional[str] = "Sentinel"
    description: Optional[str] = "Generated Sentinel"

class SaveAsWatchdogRequest(BaseModel):
    name: str
    description: str
    target_folder: str
    category_name: str
    root_group: QueryGroup
    selected_columns: Optional[List[QueryRule]] = None
    scope: str = "project"

@router.get("/all-categories")
async def get_all_categories():
    """
    Returns every model category from the current Revit project.

    The Builder is a design-time tool, so when Revit is offline this falls back
    to the last-seen category list or the static common catalog instead of an
    empty list.
    """
    result = get_model_categories()
    categories = result.get("categories") or []
    if categories:
        query_offline_catalog.remember_categories(categories)
        return {"categories": categories, "error_message": result.get("error_message", "")}
    fallback = query_offline_catalog.offline_categories()
    return {"categories": fallback, "error_message": "", "offline": True}

@router.get("/parameters/{category_name}")
async def get_params(category_name: str):
    """
    Returns available parameters for a specific Revit category.

    Falls back to the last-seen list or the static catalog when Revit is
    offline, so the Builder can still generate code without a live document.
    """
    response = script_service.get_category_parameters_logic(category_name)
    parameters = response.get("parameters") or []
    if parameters:
        query_offline_catalog.remember_parameters(category_name, parameters)
        return response
    fallback = query_offline_catalog.offline_parameters(category_name)
    if fallback:
        return {"parameters": fallback, "error_message": "", "offline": True}
    if response.get("error_message"):
        raise HTTPException(status_code=500, detail=response["error_message"])
    return response

@router.post("/generate")
async def generate_code(request: GenerateQueryRequest):
    try:
        root_dict = request.root_group.dict()
        cols_dict = [c.dict() for c in request.selected_columns] if request.selected_columns else []
        
        if request.is_watchdog:
            from services.query_to_watchdog import generate_watchdog_script_content
            content = await generate_watchdog_script_content(
                request.name or "Sentinel",
                request.description or "Generated Sentinel",
                request.category_name,
                root_dict,
                cols_dict,
                request.scope
            )
            # Re-run standard generation to get the parameters list for the UI
            standard = query_service.generate_query_code(request.category_name, root_dict, cols_dict, request.scope)
            
            return {
                "logic": content,
                "params": standard["params"]
            }

        return query_service.generate_query_code(request.category_name, root_dict, cols_dict, request.scope)
    except Exception as e:
        logger.error(f"Error in generate_code: {traceback.format_exc()}")
        raise HTTPException(status_code=500, detail=str(e))

@router.post("/save-as-watchdog")
async def save_as_watchdog(request: SaveAsWatchdogRequest):
    """
    Generates and saves a Watchdog script from visual rules.
    """
    try:
        root_dict = request.root_group.dict()
        cols_dict = [c.dict() for c in request.selected_columns] if request.selected_columns else []
        return await generate_watchdog_script(
            request.name,
            request.description,
            request.target_folder,
            request.category_name,
            root_dict,
            cols_dict,
            request.scope
        )
    except Exception as e:
        raise HTTPException(status_code=500, detail=str(e))
