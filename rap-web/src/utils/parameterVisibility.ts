import type { ScriptParameter } from '@/types/scriptModel';

/**
 * Evaluates a visibility condition for a parameter
 * @param condition - The condition string (e.g., "creationMode == 'Grid'" or just "ShowAdvanced")
 * @param allParams - All parameters to evaluate against
 * @returns true if the parameter should be visible, false otherwise
 */
export const evaluateVisibilityCondition = (
    condition: string | undefined,
    allParams: ScriptParameter[]
): boolean => {
    if (!condition) return true;

    const operators = ['==', '!='];
    const operator = operators.find(op => condition.includes(op));

    if (!operator) {
        // No operator found - treat as a simple boolean property reference
        // e.g., "ShowAdvanced" means "visible when ShowAdvanced is true"
        const paramName = condition.trim();
        const param = allParams.find(p => p.name === paramName);
        if (!param) {
            return true; // If referenced param doesn't exist, default to visible
        }
        // Evaluate truthiness: true, "true", "True", non-empty strings, non-zero numbers
        const val = param.value;
        if (typeof val === 'boolean') return val;
        if (typeof val === 'string') return val.toLowerCase() === 'true';
        if (typeof val === 'number') return val !== 0;
        return false;
    }

    const parts = condition.split(operator);
    if (parts.length !== 2) {
        return true;
    }

    const paramName = parts[0].trim();
    let expectedValueStr = parts[1].trim();

    if ((expectedValueStr.startsWith("'") && expectedValueStr.endsWith("'")) || (expectedValueStr.startsWith('"') && expectedValueStr.endsWith('"'))) {
        expectedValueStr = expectedValueStr.substring(1, expectedValueStr.length - 1);
    }

    const param = allParams.find(p => p.name === paramName);
    if (!param) {
        return true;
    }

    const actualValue = param.value;
    let result = false;

    if (operator === '==') {
        result = String(actualValue) == String(expectedValueStr);
    } else if (operator === '!=') {
        result = String(actualValue) != String(expectedValueStr);
    }

    return result;
};


/**
 * Filters parameters based on their visibility conditions
 * @param params - All parameters
 * @returns Only the visible parameters
 */
export const filterVisibleParameters = (params: ScriptParameter[]): ScriptParameter[] => {
    return params.filter(p => {
        // Only check legacy visibleWhen for hiding
        return evaluateVisibilityCondition(p.visibleWhen, params);
    });
};

/** Everything the UI needs to know about one parameter at the current values. */
export interface ParameterState {
    visible: boolean;
    enabled: boolean;
    /** The parameter that gates this one, if any. */
    controlledBy?: string;
    /** Plain-language reason it is inert, e.g. `Turn on "Narrow the audit to specific rooms" to enable`. */
    disabledReason?: string;
}

const normalise = (value: unknown): string => {
    if (typeof value === 'boolean') return value ? 'true' : 'false';
    if (value === null || value === undefined) return '';
    return String(value).trim().toLowerCase();
};

/** Boolean-aware compare. The old `String(a) === String(b)` treated `true` and `"True"` as different. */
export const valueMatches = (actual: unknown, expected: unknown): boolean =>
    normalise(actual) === normalise(expected);

const describeGate = (controller: ScriptParameter, expected: string): string => {
    // The script author's description beats the raw C# property name — the reader sees
    // the form, not the source.
    const label = (controller.description && controller.description.trim()) || controller.name;
    if (normalise(expected) === 'true') return `Turn on "${label}" to enable`;
    if (normalise(expected) === 'false') return `Turn off "${label}" to enable`;
    return `Set "${label}" to "${expected}" to enable`;
};

/**
 * Resolve EVERY parameter's state from one snapshot, once.
 *
 * The old form asked four render paths to decide independently whether a parameter was
 * enabled, and each action button then inherited a bare `disabled` flag with no reason.
 * One resolved map is now the single source of truth for the form, its groups, the
 * playlist configurator and validation — so a control cannot look live while being inert.
 */
export const resolveParameterStates = (params: ScriptParameter[]): Map<string, ParameterState> => {
    const byName = new Map(params.map(p => [p.name, p]));
    const states = new Map<string, ParameterState>();

    params.forEach(p => {
        const visible = evaluateVisibilityCondition(p.visibleWhen, params);
        const expected = p.enabledWhenValue;
        const controller = p.enabledWhenParam && expected !== undefined && expected !== ""
            ? byName.get(p.enabledWhenParam)
            : undefined;

        // A gate naming a missing parameter never disabled anything; keep that behaviour.
        const enabled = !controller || valueMatches(controller.value, expected);
        states.set(p.name, {
            visible,
            enabled,
            controlledBy: controller ? controller.name : undefined,
            disabledReason: (!enabled && controller) ? describeGate(controller, expected!) : undefined,
        });
    });
    return states;
};

/** Parameters the user can actually act on — hidden or gated ones must not block Run. */
export const getActionableParameters = (
    params: ScriptParameter[],
    states: Map<string, ParameterState>
): ScriptParameter[] => params.filter(p => {
    const state = states.get(p.name);
    return (state?.visible ?? true) && (state?.enabled ?? true);
});

/** Backwards-compatible single-parameter helpers for older call sites. */
export const isParameterEnabled = (param: ScriptParameter, allParams: ScriptParameter[]): boolean =>
    resolveParameterStates(allParams).get(param.name)?.enabled ?? true;

export const getEnabledWhenHint = (param: ScriptParameter, allParams: ScriptParameter[]): string | undefined =>
    resolveParameterStates(allParams).get(param.name)?.disabledReason;

/**
 * Validates parameters according to their `required` and `pattern` attributes.
 * @param params - The parameters to validate (should be visible params).
 * @returns An array of validation error strings. Empty if all valid.
 */
export const validateParameters = (params: ScriptParameter[]): string[] => {
    const errors: string[] = [];
    params.forEach(p => {
        const valStr = p.value === undefined || p.value === null ? '' : String(p.value).trim();

        if ((p.required || p.pattern) && valStr === '') {
            errors.push(`${p.name} Required`);
        }

        if (p.pattern && valStr !== '') {
            if (p.inputType === 'File' || p.inputType === 'SaveFile') {
                // File extension validation (e.g., "*.jpg;*.png" or "jpg,png")
                const extensions = p.pattern.split(/[,;]/)
                    .map(ext => ext.replace('*', '').replace('.', '').toLowerCase().trim())
                    .filter(ext => ext !== '');

                const valLower = valStr.toLowerCase();
                const isValid = extensions.some(ext => valLower.endsWith(ext));

                if (!isValid) {
                    errors.push(`${p.name} must match: ${p.pattern}`);
                }
            } else {
                // Standard Regex validation
                try {
                    if (!new RegExp(p.pattern).test(valStr)) {
                        // V3 Enhancement: If the pattern is a simple anchored string (like ^APPLY$), 
                        // extract the word and show a helpful hint.
                        const match = p.pattern.match(/^\^([a-zA-Z0-9_-]+)\$$/);
                        if (match) {
                            errors.push(`${p.name} must be exactly: ${match[1]}`);
                        } else {
                            errors.push(`${p.name} format is invalid`);
                        }
                    }
                } catch (e) {
                    console.error(`Invalid regex pattern for parameter ${p.name}:`, p.pattern);
                }
            }
        }
    });
    return errors;
};
