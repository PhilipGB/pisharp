// Minimal Pi-compatible TypeBox-compatible schema builder shim.
// Produces plain JSON Schema objects; extension TypeScript types are erased.

const OPTIONAL = new WeakSet();
const READONLY = new WeakSet();

function clone(value) {
  if (Array.isArray(value)) return value.map(clone);
  if (value && typeof value === "object") {
    const out = {};
    for (const [k, v] of Object.entries(value)) out[k] = clone(v);
    return out;
  }
  return value;
}

function withOptions(schema, options) {
  if (!options || typeof options !== "object") return schema;
  for (const [k, v] of Object.entries(options)) {
    if (v === undefined) continue;
    schema[k] = clone(v);
  }
  return schema;
}

function primitive(type, options) {
  return withOptions({ type }, options);
}

function isPlainSchema(value) {
  return value !== null && typeof value === "object";
}

const Type = {
  Any: (options) => withOptions({}, options),
  Unknown: (options) => withOptions({}, options),
  Never: (options) => withOptions({ not: {} }, options),
  String: (options) => primitive("string", options),
  Number: (options) => primitive("number", options),
  Integer: (options) => primitive("integer", options),
  Boolean: (options) => primitive("boolean", options),
  Null: (options) => withOptions({ type: "null" }, options),
  Undefined: (options) => withOptions({}, { ...options, not: {} }),
  Void: (options) => withOptions({}, options),
  BigInt: (options) => withOptions({ type: "integer" }, options),
  Symbol: (options) => withOptions({}, options),
  Date: (options) => withOptions({ type: "string", format: "date-time" }, options),
  Literal: (value, options) => {
    const out = value === null
      ? { type: "null" }
      : typeof value === "string"
        ? { type: "string", const: value }
        : typeof value === "number"
          ? { type: "number", const: value }
          : typeof value === "boolean"
            ? { type: "boolean", const: value }
            : { const: clone(value) };
    return withOptions(out, options);
  },
  Const: (value, options) => Type.Literal(value, options),
  Array: (items, options) => withOptions({ type: "array", items: clone(items) }, options),
  Tuple: (items, options) => withOptions({
    type: "array",
    additionalItems: false,
    items: items.map(clone),
    minItems: items.length,
  }, options),
  Object: (properties = {}, options) => {
    const props = {};
    const required = [];
    for (const [key, value] of Object.entries(properties)) {
      const schema = clone(value);
      props[key] = schema;
      if (!OPTIONAL.has(value) && !READONLY.has(value)) required.push(key);
    }
    const out = { type: "object" };
    if (required.length > 0) out.required = required;
    out.properties = props;
    return withOptions(out, options);
  },
  Record: (key, value, options) => {
    let pattern = "^.*$";
    if (key && typeof key === "object") {
      if (key.const !== undefined) pattern = "^" + String(key.const).replace(/[.*+?^${}()|[\]\\]/g, "\\$&") + "$";
      else if (Array.isArray(key.enum)) pattern = "^(" + key.enum.map((x) => String(x).replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("|") + ")$";
      else if (key.type === "number" || key.type === "integer") pattern = "^[0-9]+$";
    }
    return withOptions({ type: "object", patternProperties: { [pattern]: clone(value) } }, options);
  },
  Union: (anyOf, options) => withOptions({ anyOf: anyOf.map(clone) }, options),
  Intersect: (allOf, options) => withOptions({ allOf: allOf.map(clone) }, options),
  Optional: (schema, options) => {
    const out = clone(schema);
    withOptions(out, options);
    OPTIONAL.add(out);
    return out;
  },
  Readonly: (schema, options) => {
    const out = clone(schema);
    withOptions(out, options);
    READONLY.add(out);
    out.readonly = true;
    return out;
  },
  Immutable: (schema, options) => Type.Readonly(schema, options),
  Unsafe: (schema, options) => withOptions(clone(schema), options),
  Ref: (ref, options) => withOptions({ $ref: typeof ref === "string" ? ref : ref.$id }, options),
  Refine: (schema, _predicate, options) => withOptions(clone(schema), options),
  Not: (schema, options) => withOptions({ not: clone(schema) }, options),
  Partial: (schema, options) => {
    const out = clone(schema);
    if (out.required) delete out.required;
    return withOptions(out, options);
  },
  Required: (schema, options) => {
    const out = clone(schema);
    if (out.properties) out.required = Object.keys(out.properties);
    return withOptions(out, options);
  },
  Pick: (schema, keys, options) => {
    const out = clone(schema);
    const props = {};
    for (const key of keys) if (out.properties && out.properties[key]) props[key] = out.properties[key];
    out.properties = props;
    if (Array.isArray(out.required)) out.required = out.required.filter((k) => keys.includes(k));
    return withOptions(out, options);
  },
  Omit: (schema, keys, options) => {
    const out = clone(schema);
    const props = {};
    for (const [key, value] of Object.entries(out.properties ?? {})) if (!keys.includes(key)) props[key] = value;
    out.properties = props;
    if (Array.isArray(out.required)) out.required = out.required.filter((k) => !keys.includes(k));
    return withOptions(out, options);
  },
  Exclude: (_schema, _excluded, options) => Type.Any(options),
  Extract: (schema, _filter, options) => Type.Unsafe(schema, options),
  Enum: (values, options) => {
    if (Array.isArray(values)) return Type.Union(values.map((v) => Type.Literal(v)), options);
    const entries = Object.values(values ?? {});
    return withOptions({ enum: entries }, options);
  },
  KeyOf: (schema, options) => {
    const keys = Object.keys(schema?.properties ?? {});
    return Type.Union(keys.map((k) => Type.Literal(k)), options);
  },
  Index: (schema, key, options) => {
    if (schema?.properties && typeof key === "string" && schema.properties[key]) return Type.Unsafe(schema.properties[key], options);
    if (schema?.patternProperties) {
      const first = Object.values(schema.patternProperties)[0];
      if (first) return Type.Unsafe(first, options);
    }
    return Type.Any(options);
  },
  NonNullable: (schema, options) => Type.Unsafe(schema, options),
  Capitalize: (schema, options) => Type.Unsafe(schema, options),
  Lowercase: (schema, options) => Type.Unsafe(schema, options),
  Uppercase: (schema, options) => Type.Unsafe(schema, options),
  Uncapitalize: (schema, options) => Type.Unsafe(schema, options),
  IsOptional: (schema) => OPTIONAL.has(schema),
  IsReadonly: (schema) => READONLY.has(schema),
  IsObject: (schema) => schema?.type === "object",
  IsArray: (schema) => schema?.type === "array",
  IsString: (schema) => schema?.type === "string",
  IsNumber: (schema) => schema?.type === "number",
  IsInteger: (schema) => schema?.type === "integer",
  IsBoolean: (schema) => schema?.type === "boolean",
  IsNull: (schema) => schema?.type === "null",
  IsAny: (schema) => schema && Object.keys(schema).length === 0,
  IsUnknown: (schema) => schema && Object.keys(schema).length === 0,
  IsSchema: (schema) => isPlainSchema(schema),
};

export { Type };
export const Optional = Type.Optional;
export const Readonly = Type.Readonly;
const ObjectSchema = Type.Object;
export { ObjectSchema as Object };
export default { Type };

export function __schemaClone(schema) { return clone(schema); }
