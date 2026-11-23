import { useMemo } from 'react';
import type { ScriptParameter } from '@/types/scriptModel';
import { resolveParameterStates, type ParameterState } from '@/utils/parameterVisibility';

/**
 * One derived state map for the whole parameter form.
 *
 * Every consumer — ungrouped fields, groups, playlist configurator and validation —
 * reads this same map, so a parameter cannot be "enabled" in one place and inert in
 * another. Recomputed only when the parameter snapshot actually changes.
 */
export const useParameterStates = (params: ScriptParameter[]): Map<string, ParameterState> =>
    useMemo(() => resolveParameterStates(params), [params]);
