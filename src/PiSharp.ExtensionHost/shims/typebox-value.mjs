// Basic runtime validation helpers compatible with extension usage of typebox/value.

function typeOfValue(value) {
  if (value === null) return "null";
  if (Array.isArray(value)) return "array";
  if (typeof value === "number") return Number.isInteger(value) ? "integer" : "number";
  if (typeof value === "bigint") return "integer";
  if (typeof value === "undefined") return "undefined";
  return typeof value;
}

function matchesType(expected, value) {
  const actual = typeOfValue(value);
  if (expected === "number") return actual === "number" || actual === "integer";
  if (expected === "integer") return actual === "integer" || (typeof value === "number" && Number.isInteger(value));
  return actual === expected;
}

export function Check(schema, value) {
  if (!schema || typeof schema !== "object") return true;
  if (schema.anyOf) {
    if (!schema.anyOf.some((branch) => Check(branch, value))) return false;
  }
  if (schema.allOf) {
    if (!schema.allOf.every((branch) => Check(branch, value))) return false;
  }
  if (schema.not && Check(schema.not, value)) return false;
  if (schema.oneOf) {
    if (schema.oneOf.filter((branch) => Check(branch, value)).length !== 1) return false;
  }
  if (schema.const !== undefined && JSON.stringify(schema.const) !== JSON.stringify(value)) return false;
  if (Array.isArray(schema.enum) && !schema.enum.some((entry) => JSON.stringify(entry) === JSON.stringify(value))) return false;
  if (schema.type && !matchesType(schema.type, value)) return false;
  if (typeof value === "number" && schema.type !== undefined) {
    if (typeof schema.minimum === "number" && value < schema.minimum) return false;
    if (typeof schema.maximum === "number" && value > schema.maximum) return false;
    if (typeof schema.exclusiveMinimum === "number" && value <= schema.exclusiveMinimum) return false;
    if (typeof schema.exclusiveMaximum === "number" && value >= schema.exclusiveMaximum) return false;
    if (typeof schema.multipleOf === "number" && schema.multipleOf > 0 && Math.abs(value / schema.multipleOf - Math.round(value / schema.multipleOf)) > 1e-9) return false;
  }
  if (typeof value === "string") {
    if (typeof schema.minLength === "number" && value.length < schema.minLength) return false;
    if (typeof schema.maxLength === "number" && value.length > schema.maxLength) return false;
    if (typeof schema.pattern === "string") {
      try { if (!new RegExp(schema.pattern).test(value)) return false; } catch { /* invalid pattern */ }
    }
  }
  if (Array.isArray(value)) {
    if (typeof schema.minItems === "number" && value.length < schema.minItems) return false;
    if (typeof schema.maxItems === "number" && value.length > schema.maxItems) return false;
    if (typeof schema.items === "object" && !Array.isArray(schema.items)) {
      for (let i = 0; i < value.length; i++) if (!Check(schema.items, value[i])) return false;
    }
    if (Array.isArray(schema.items)) {
      for (let i = 0; i < Math.min(value.length, schema.items.length); i++) if (!Check(schema.items[i], value[i])) return false;
      if (schema.additionalItems === false && value.length > schema.items.length) return false;
    }
  }
  if (value && typeof value === "object" && !Array.isArray(value)) {
    const props = schema.properties ?? {};
    if (Array.isArray(schema.required)) {
      for (const key of schema.required) if (!(key in value)) return false;
    }
    for (const [key, property] of Object.entries(props)) {
      if (key in value && !Check(property, value[key])) return false;
    }
    if (schema.additionalProperties === false) {
      for (const key of Object.keys(value)) if (!(key in props)) return false;
    }
    if (schema.patternProperties && typeof schema.patternProperties === "object") {
      for (const [key, item] of Object.entries(value)) {
        for (const [pattern, property] of Object.entries(schema.patternProperties)) {
          if (new RegExp(pattern).test(key) && !Check(property, item)) return false;
        }
      }
    }
  }
  return true;
}

export function* Errors(schema, value, path = []) {
  if (Check(schema, value)) return;
  const at = "$" + (path.length ? "." + path.join(".") : "");
  if (schema?.type && !matchesType(schema.type, value)) {
    yield { type: 51, schema, path: at, value, message: `Expected ${schema.type}` };
    return;
  }
  if (schema?.anyOf && !schema.anyOf.some((branch) => Check(branch, value))) {
    yield { type: 50, schema, path: at, value, message: "Expected value to match a union branch" };
    return;
  }
  if (value && typeof value === "object" && !Array.isArray(value) && schema?.properties) {
    for (const key of schema.required ?? []) {
      if (!(key in value)) yield { type: 45, schema, path: at + "." + key, value: undefined, message: "Required property" };
    }
    for (const [key, property] of Object.entries(schema.properties)) {
      if (key in value) yield* Errors(property, value[key], [...path, key]);
    }
    return;
  }
  if (Array.isArray(value) && schema?.items && !Array.isArray(schema.items)) {
    for (let i = 0; i < value.length; i++) yield* Errors(schema.items, value[i], [...path, i]);
    return;
  }
  yield { type: 6, schema, path: at, value, message: "Value does not match schema" };
}

export function Convert(schema, value) {
  if (!schema || typeof schema !== "object") return value;
  if (schema.type === "string" && typeof value !== "string") {
    if (typeof value === "number" || typeof value === "boolean" || typeof value === "bigint") return String(value);
  }
  if ((schema.type === "number" || schema.type === "integer") && typeof value === "string") {
    const parsed = Number(value);
    if (!Number.isNaN(parsed)) return schema.type === "integer" ? Math.trunc(parsed) : parsed;
  }
  if (schema.type === "boolean" && typeof value === "string") {
    if (value === "true" || value === "1") return true;
    if (value === "false" || value === "0") return false;
  }
  if (value && typeof value === "object" && !Array.isArray(value) && schema.properties) {
    const out = { ...value };
    for (const [key, propSchema] of Object.entries(schema.properties)) {
      if (key in out) out[key] = Convert(propSchema, out[key]);
    }
    return out;
  }
  if (Array.isArray(value) && schema.items && !Array.isArray(schema.items)) {
    return value.map((item) => Convert(schema.items, item));
  }
  return value;
}

export function Default(schema, value) {
  if (value !== undefined) return value;
  if (schema && "default" in schema) return structuredClone(schema.default);
  if (schema?.type === "object" && schema.properties) {
    const out = {};
    for (const [key, property] of Object.entries(schema.properties)) {
      if ("default" in property) out[key] = structuredClone(property.default);
    }
    return out;
  }
  if (schema?.type === "array") return [];
  if (schema?.type === "object") return {};
  return value;
}

export function Cast(schema, value) { return Convert(schema, value); }
export function Decode(schema, value) { return value; }
export function Encode(schema, value) { return value; }
export function Clone(value) { return structuredClone(value); }
export function Equal(left, right) { return JSON.stringify(left) === JSON.stringify(right); }
export function Clean(schema, value) { return Convert(schema, value); }
export function Create(schema) { return Default(schema, undefined); }
export function Has(schema, value, path) {
  let cur = value;
  for (const segment of String(path).split("/").filter(Boolean)) cur = cur?.[segment];
  return Check(schema, cur);
}
export function Mutate(schema, value, fn) { fn(value); return value; }
