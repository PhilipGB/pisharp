# JSON Schema validation and coercion

Matrix: `SCHEMA-001`, `SCHEMA-002`. Fixtures: `schema_contracts`, `schema_suite`.

Pi's `pi-schema` package compiles JSON Schema drafts 2020-12 and 7 into a reusable
validator, explains failures as JSON Pointer errors, offers an optional coercion pass for loosely
typed input, and provides typed-free JSON Schema builders. Validation is driven by plain schema
data; compiling never mutates or retains ownership of the schema, and frozen or shared schema
objects are valid input.

The language-neutral contract is defined by the schemas, values, errors and events below. The C#
port exposes it through `PiSharp.Core.Schema.JsonSchema` (`Compile`, `CompileCoercing`, `Equal`),
`SchemaValidator` (`Check`, `Errors`, `Validate`), `CoercingValidator` (`Coerce`, `Parse`),
`SchemaBuilders` and `SchemaFormats`. `schema_suite` replays the full vendored JSON Schema Test
Suite for drafts 2020-12 and 7 (all core, optional and format groups) against the oracle; every
group must agree on `check` and on `errors().length == 0`. `schema_contracts` covers exact error
messages, references, formats, builders, equality and coercion.

## Model {#model}

A schema is `true`, `false`, or a JSON object. Any other schema value fails compilation with the
message `A schema must be an object or a boolean, got <JSON>` (`schema_contracts.malformed_schema`,
`malformed_root`). Schema keywords with non-matching value kinds are ignored as described below;
unknown keywords and the neutral annotation/vocabulary keywords (`$schema`, `$comment`, `title`,
`description`, `default`, `examples`, `deprecated`, `readOnly`, `writeOnly`, `$defs`, `definitions`,
`contentEncoding`, `contentMediaType`, `minContains`, `maxContains`, `$vocabulary`) do not
constrain a value.

A runtime value is one of: JSON null, boolean, string, finite number, array, object, plus the
non-JSON extensions `bytes` (byte sequence), `bigint` (arbitrary precision integer) and `undefined`.
JSON object keys are own string properties; a property whose value is `undefined` counts as
absent for an optional property, while a required property holding `undefined` is present and is
accepted only if its property schema accepts `undefined` (`schema_contracts.undefined_required`).
Numbers must be finite to satisfy `type: "number"` or `"integer"`; `NaN` and infinities fail
(`schema_contracts.nan_number`). Integers are finite numbers with no fractional part; an integer
also satisfies `number`, but a number type does not accept a `bigint`.

Compile options:
- `draft`: `"2020-12"` (default) or `"7"`.
- `formats`: optional map of format name to string predicate. Without it `format` is only an
  annotation, as 2020-12 requires (`schema_contracts.format_annotation_off`).
- `schemas`: documents by URI used to resolve `$ref` to other documents
  (`schema_contracts.registered_schema`).
- `unresolvedRefs`: `"throw"` (default) makes an unresolved reference throw at compile time;
  `"reject"` compiles it as `false`, so only values at that place fail, with error
  `unresolved reference <ref>` (`schema_contracts.unresolved_throw`, `unresolved_reject`).
- `coerce`: when true, returns a coercing validator with `coerce` and `parse`
  (`schema_contracts.coerce_basic`).

Compilation throws for a malformed schema and, with `unresolvedRefs: "throw"`, for every reachable
unresolved `$ref`/`$dynamicRef` (`schema_contracts.malformed_schema`, `unresolved_throw`). Under
draft 7 a schema containing a string `$ref` ignores every sibling keyword and `$id`, matching draft
7's reference semantics; draft 2020-12 applies `$ref` alongside siblings
(`schema_contracts.draft7_ref_siblings`, `draft2020_ref_siblings`).

## Schema resolution {#resolution}

The root schema base URI is `https://json-schema.invalid/root.json`. Registered documents are keyed
by their URI with the fragment removed. Resolution follows RFC 3986/WHATWG URL rules: relative
references resolve against the base, dot segments are removed, authorities are normalized, and
fragment-only references retain the base document. Anonymous schemas resolve relative references
against the default base.

The resolver indexes schema resources on demand by walking only schema-holding keywords:
single-schema keywords (`additionalProperties`, `propertyNames`, `contains`, `not`, `if`, `then`,
`else`, `unevaluatedProperties`, `unevaluatedItems`, `additionalItems`, `contentSchema`, `items`),
map keywords (`properties`, `patternProperties`, `$defs`, `definitions`, `dependentSchemas`,
`dependencies`), and array keywords (`allOf`, `anyOf`, `oneOf`, `prefixItems`, `items`). Annotations
inside `enum`, `const` or unknown keywords do not declare resources or anchors.

`$id` changes a schema resource's base to its resolved URI without the fragment (a fragment
declares an anchor). In draft 7 a `$ref` makes `$id` inert, and an `$id` beginning with `#` is an
anchor without changing the base. In 2020-12 `$anchor` defines a plain-name anchor at the current
base; `$dynamicAnchor` defines both a plain anchor and a dynamic anchor. A relative root `$id`
applies exactly once, including under unwrapping/unevaluated keywords
(`schema_contracts.root_relative_id`, `relative_id_unevaluated`, `nested_relative_id_errors`).

A reference resolves to a document root, a JSON Pointer fragment (keys split on `/`, with `~1`
decoded to `/` and `~0` to `~`), or an anchor (`<doc>#<name>`). Missing refs throw
`Unresolved $ref <ref> (no schema registered for <doc>)`, missing pointers
`Unresolved $ref #<fragment> in <doc>`, and missing anchors
`Unresolved $ref <ref> (no anchor <fragment> in <doc>)`. With `unresolvedRefs: "reject"`, any
resolution failure records the resolved reference URI as unresolved and compiles as `false`.

`$dynamicRef` first resolves its initial target. It is bookended only when the resolved URI has a
non-pointer name `N`, the initial target is a schema object with `$dynamicAnchor: N`; otherwise it
behaves as `$ref`. A bookended dynamic reference searches the dynamic scope (resource bases pushed
while evaluating schema resources, outermost first) for the first resource declaring
`#N` via `$dynamicAnchor`; if none exists it evaluates the initial target
(`schema_contracts.dynamic_ref_tree`, `dynamic_ref_nested_override`).

## Validation {#validation}

Validation checks a schema against a value in three layers:

1. Type and type-specific keyword groups. Keywords are grouped by the value kind they constrain:
   - `type: "bytes"` uses `minLength`/`maxLength` in bytes and skips JSON groups.
   - string group: `minLength`, `maxLength` count Unicode code points (an unpaired surrogate is one
     code point), `pattern` (ECMAScript regular expression semantics), `format` when enabled.
   - numeric group: `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf`.
     Bounds apply to numbers and `bigint` values and may be either kind. `multipleOf` uses exact
     decimal arithmetic for finite decimal numbers (`0.0075` is a multiple of `0.0001`) and exact
     bigint division when either side is bigint; a bigint is never a multiple of a fraction or of
     zero (`schema_contracts.bigint_errors`, `bigint_multiple_large`, `multiple_decimals`).
   - object group: `properties`, `required`, `patternProperties`, `additionalProperties`,
     `propertyNames`, `minProperties`, `maxProperties`, `dependentRequired`, `dependentSchemas`
     (2020-12), and `dependencies` (array => dependent-required, schema => dependent-schema, in both
     drafts). Declared property schemas apply to own present properties; optional properties with
     `undefined` are absent; `required` follows the undefined rule above. `patternProperties` runs
     for every matching own key, including keys also named in `properties`; `additionalProperties`
     applies only when no declared or pattern property matched. A `false` additional schema rejects
     the key. Property names in `required` that are not declared in `properties` are only checked
     for key presence through `additionalProperties`/pattern handling, matching the reference
     object check.
   - array group: `prefixItems` (2020-12) or draft-7 `items` array gives item schemas by index;
     `items` (or draft-7 `additionalItems` after an `items` array) applies after the prefix;
     `items: false` rejects items past the prefix. `minItems`, `maxItems`, `uniqueItems` (deep JSON
     equality), and `contains` with `minContains`/`maxContains` (draft 7 always uses min 1, no max)
     complete the group. Tuple items are not wrapped by coercion.
   If a schema names a single type and a corresponding group is active, that group's type guard
   replaces the separate type check; otherwise a type keyword is checked by the type bits, where
   `integer` matches integral finite numbers, `number` matches finite numbers, unknown type names
   match nothing, and a type array is a bitmask union (`schema_contracts.type_array_words`).
2. In-place keywords: `enum` (strict primitive or deep equality; up to 8 primitives compare by
   strict equality, larger enums use set membership), `const`, `allOf`, `anyOf`, `oneOf`, `not`,
   `if`/`then`/`else` (only active when `if` is present and at least one of `then`/`else` is
   present), `$ref`, and `$dynamicRef` (`schema_contracts.refs_local`, `anchor_ref`,
   `draft7_ref_siblings`).
3. `unevaluatedProperties` / `unevaluatedItems` (2020-12 only) track annotations from successful
   evaluation. Annotations are property names evaluated by `properties`, `patternProperties` and
   `additionalProperties`; item prefix positions and `contains` matches; array rest items evaluated
   by `items`/`additionalItems`; and results of `allOf`, passing `anyOf`/`oneOf` branches, `if` (and
   the chosen branch), `$ref`/`$dynamicRef`, and `dependentSchemas`. A schema using an
   `unevaluated*` keyword evaluates its own annotations in isolation before exposing them, and
   plain sibling keywords still run first (`schema_contracts.unevaluated_props`,
   `unevaluated_props_schema`, `unevaluated_props_anyof`, `unevaluated_items`,
   `unevaluated_items_contains`).

Boolean schemas `true`/`false` accept/reject every value. `anyOf` accepts if at least one branch
passes; `oneOf` accepts exactly one; `allOf` all; `not` negates. A draft-7 schema with a string
`$ref` evaluates only that reference. Object and array keywords do not constrain values of other
kinds unless `type` explicitly requires that kind.

ECMAScript pattern translation handling covers JSON Schema pattern syntax used by the reference:
ASCII `\d`/`\w`/`\s` classes, `^`/`$` whole-string anchors, non-BMP literals with quantifiers,
Unicode property escapes such as `\p{Letter}` and `\p{digit}`, control escapes, and empty character
classes `[]`/`[^]`. `format: "regex"` validates with ECMAScript `u`-flag grammar; Python-style
comments/global inline flags/Python named groups and identity escapes invalid under `u` fail,
while named groups, lookbehind and empty classes are accepted (`schema_suite` optional/format
groups, `schema_contracts.format_email_on`).

## Errors {#errors}

`check(value)` returns a boolean and allocates no errors. `errors(value)` returns an ordered list
of `{path, keyword, message}`; it is empty exactly when `check` is true. `validate(value)` returns
`{ok: true, value}` with the original value or `{ok: false, errors}`. Paths are JSON Pointers:
the root is `""`, child fields are `/<escaped-key>` with `~` written `~0` and `/` written `~1`,
and array items are `/<index>`.

Error ordering follows a walk over the failed schema:
- `false` schema: keyword `false`, message `no value is allowed here`.
- `type`: `expected <types joined by " or ">, got <kind>`, where kinds are `null`, `boolean`,
  `string`, `integer`, `number`, `array`, `object`, `bytes`, `bigint`, `undefined`, or non-finite
  number text (`NaN`, `Infinity`); this error stops further errors for that node.
- `enum`: `expected one of <JSON array>`, listing at most 20 values then
  `, ... and <N> more]`; `const`: `expected <JSON value>`.
- strings: `minLength` `expected at least N characters`, `maxLength`
  `expected at most N characters`, `pattern` `expected to match <pattern>`, `format`
  `expected format <name>`. Bytes errors use `bytes` instead of `characters`.
- numbers: `minimum` `expected >= B`, `maximum` `expected <= B`, `exclusiveMinimum`
  `expected > B`, `exclusiveMaximum` `expected < B`, `multipleOf` `expected a multiple of B`.
- objects: `required` `missing` at the field path; property/pattern/additional errors recurse at
  the field path (additional false: keyword `additionalProperties`, `unknown field`);
  `propertyNames` `invalid property name` at the field path; `minProperties`
  `expected at least N properties`; `maxProperties` `expected at most N properties`;
  dependent-required `required when <key> is present` at the missing field; schema dependencies
  recurse at the object path. `dependentRequired` and `dependentSchemas` are ignored under draft 7;
  draft-7 `dependencies` applies in both drafts (`schema_contracts.dependent_2020`,
  `draft7_dependencies`).
- arrays: item errors recurse first in index order, then `minItems`, `maxItems`, `uniqueItems`
  (`expected unique items`), and `contains` (`expected at least N matching item(s)`,
  `expected at most N matching item(s)`, or `expected between M and N matching items`)
  (`schema_contracts.contains_messages`, `contains_messages_min`, `contains_messages_max`, `contains_messages_range`).
- combinations: `allOf` recurses each branch; `not` fails with `must not match the schema in not`;
  `if` recurses the failing chosen branch; `$ref` recurses the target (memoized per target/object/
  path); unresolved reference emits keyword `$ref` `unresolved reference <ref>`.
  `anyOf`/`oneOf`: if more than one branch matches for `oneOf`, one error
  `matches more than one alternative`; if none matches, tagged object unions (every branch requires
  a distinct primitive `const` on a property of the first branch) report at the tag property
  `expected one of <values>` or recurse into the branch selected by the tag. Otherwise the branch
  explaining the failure with the most declared properties of the object, then deepest first error,
  supplies its errors; if none, `matches no alternative` (`schema_contracts.block_tagged`,
  `oneof_blame`, `shared_ref_errors`).
- `unevaluatedProperties`: `unknown field` at the field for false schema; else recurse at the
  field. `unevaluatedItems`: `unexpected item` at the item index for false; else recurse.
- `$dynamicRef` with no detailed errors reports `does not match the dynamically referenced schema`.
- If explanation finds no nested error although `check` failed, it returns one root error
  `{path: "", keyword: "schema", message: "invalid"}`.

Message examples and JSON pointer escaping are fixture-locked in `schema_contracts.read_errors`,
`pointer_escape`, `errors_string`, `errors_number`, `errors_array`, `errors_object`,
`errors_type_names`, `errors_not_if`, `errors_unions`, `errors_unevaluated`, `errors_unevaluated_items`, `errors_lengths_emoji`,
`enum_many`.

## Builders {#builders}

Builders return ordinary JSON Schema objects (never custom types at runtime). Every builder accepts
annotation keys `title`, `description`, `examples`, `deprecated`, `default`; annotations never
change validation and defaults are never inserted. Builder calls in `schema_contracts.builders_suite`
compare exact schema objects.

| Builder | Output schema | Notes |
|---|---|---|
| `str(options)` | `{type:"string", ...options}` | accepts `minLength`, `maxLength`, `pattern`, `format` |
| `num(options)` / `int(options)` | `{type:"number"|"integer", ...options}` | numeric bounds |
| `bigint(options)` | `{type:"bigint", ...options}` | bigint bounds (`minimum` etc.) |
| `bool()` / `nul()` / `unknown()` | `{type:"boolean"}` / `{type:"null"}` / `{}` | unknown copies annotations only |
| `bytes(options)` | `{type:"bytes", ...options}` | length bounds in bytes |
| `lit(value, options)` | `{const:value, ...options}` | primitive literal |
| `oneOf(values, options)` | `{enum:values, ...options}` | |
| `union(schemas, options)` | `{anyOf:schemas, ...options}` | tagged-object unions validate by tag |
| `nullable(schema, options)` | `{anyOf:[schema,{type:"null"}], ...options}` | |
| `arr(items, options)` | `{type:"array", items, ...options}` | item counts/unique |
| `tuple(items, options)` | `{type:"array", prefixItems:items, items:false, minItems:len, ...options}` | fixed positional tuple |
| `map(value, options)` | `{type:"object", additionalProperties:value, ...options}` | record |
| `obj(properties, {open, ...annotations})` | `{type:"object", properties, required? , additionalProperties:false?}` | `opt(schema)` excludes a property from `required`; `open:true` omits `additionalProperties`; `open` is not emitted |
| `unsafe(schema?)` | schema as given, `{}` default | typing escape hatch, no runtime change |
| `recursive(id, build)` | `build({$ref:id})` with `$id:id` | recursive references use plain `$id`/`$ref` |

`opt(schema)` marks a property optional inside `obj`; wrapping any schema in an array/list of
shared objects is supported by `recursive`/nested objects. Builder outputs are plain data and
compile through the same validator (`schema_contracts.builders_suite`).

## Formats {#formats}

`formats` exports standard JSON Schema 2020-12 formats plus `url` and
`json-pointer-uri-fragment` (the set adapted from TypeBox 1.3.27): `date`, `date-time`, `duration`,
`email`, `hostname`, `idn-email`, `idn-hostname`, `ipv4`, `ipv6`, `iri`, `iri-reference`,
`json-pointer`, `json-pointer-uri-fragment`, `regex`, `relative-json-pointer`, `time`, `uri`,
`uri-reference`, `uri-template`, `url`, `uuid`. Only formats present in the supplied map are
asserted. The complete vendored format suite (draft 2020-12 and 7) is replayed in `schema_suite`.

- `date` is `YYYY-MM-DD` with calendar month/day and leap-year rules; `time` is
  `HH:MM:SS[.frac]` with required `Z` or `±HH:MM` offset, leap seconds only at 23:59:60 UTC;
  `date-time` splits on `T`/`t` into a valid date and time; `duration` matches ISO-8601 duration
  grammar with ASCII digits only.
- `email`/`idn-email`: RFC-style local-part/domain or bracket IP; `idn-email` normalizes NFC and
  allows Unicode letters/digits/`-` in labels. `hostname` is ASCII LDH/punycode labels (1..63
  octets, total <=253, no trailing dot, no leading/trailing/reserved `--` hyphens); `idn-hostname`
  maps fullwidth ASCII, NFC-normalizes, strips ignored code points, maps full-stop variants to `.`,
  validates each label and punycode payload, and applies the Bidi rule to Bidi domain names
  (`schema_contracts` no hostname false positives, `schema_suite` format/hostname and
  format/idn-hostname).
- Punycode decoding/encoding follows RFC 3492; a decoded U-label must contain non-ASCII when
  decoded from `xn--`, must satisfy hyphen, combining-mark, context (middle dot, Greek keraia,
  Hebrew geresh, ZWNJ/ZWJ virama, Katakana middle dot requiring a Japanese character) and bidi rules.
- `ipv4`/`ipv6` use strict ASCII dotted-quad and IPv6 regex grammar; non-ASCII digits are rejected.
- `uri`, `uri-reference`, `uri-template`, `json-pointer`, `relative-json-pointer`,
  `json-pointer-uri-fragment` use the reference grammars; `iri`/`iri-reference` reject invalid
  characters/percent escapes/malformed schemes and validate with URL parsing, rejecting IPv4
  octets with leading zeros while accepting `file:/...` URLs.
- `uuid` accepts hyphenated 8-4-4-4-12 hex case-insensitively; `url` accepts absolute WHATWG
  parseable URLs; `regex` accepts valid ECMAScript `u` regexes.

## Coercion {#coercion}

`compile(schema, {coerce:true})` adds `coerce(value)` and `parse(value)`. `parse` coerces then
validates: `{ok:true, value}` with the coerced value or `{ok:false, errors}` with the errors of the
coerced value. `validate` never coerces, with or without the option
(`schema_contracts.coerce_basic`, `coerce_primitives`). Coercion is copy-on-write: only changed
paths are copied, unchanged nested objects/arrays retain identity, the input is never modified, and
`coerce` returns the same value reference when nothing changes (`coerce_same`,
`coerce_nested_identity` with identity path checks). Three passes run in order:

1. **Optional nulls.** Walk object `properties` and arrays (tuple items via `prefixItems` or
   draft-7 `items` array, then `items`). A `null` in an optional property whose schema rejects
   `null` and is not a `$ref` is removed as if omitted; nullable optional properties retain null.
   Declared, pattern and additional property values are walked recursively, but keys under
   `patternProperties`/`additionalProperties` are not themselves optional properties
   (`coerce_optional_nulls`, `coerce_ref_null_keep`, `coerce_array_nulls`,
   `coerce_optional_nulls`, `coerce_optional_nulls_nested`, `coerce_optional_null_keep_pattern`, `coerce_optional_null_pattern`).
2. **Conversion rules (TypeBox-compatible).** The first applicable keyword chooses the rule:
   `const` converts only to exactly the literal; `enum` keeps a matching member otherwise converts
   to the first member that converts exactly and passes the enum; `anyOf`/`oneOf` keep a value a
   branch accepts, otherwise try branches in order and keep the first conversion the whole union
   accepts; `allOf` converts with each member in turn; then `type`:
   - `string`: numbers (`String` formatting), booleans and bigints to text, `null` to `"null"`,
     `undefined` to `""`.
   - `number`: numeric strings (finite JS `Number`, including hex/binary/octal, `""` to 0),
     `"true"`/`"false"` to 1/0, booleans to 1/0, `null`/`undefined` to 0, safe-range bigint to
     number; out-of-range bigints/numeric strings remain unchanged.
   - `integer`: convert as number, then truncate toward zero.
   - `boolean`: `"true"`/`"false"` case-insensitively, `"1"`/`"0"`, 1/0, `null`/`undefined` to
     false, bigint 0/1.
   - `null`: `"null"`/`"undefined"`/`""`/`"0"`, 0, false, 0n, null/undefined to null.
   - `bigint`: integer/decimal/suffixed-`n` strings, booleans, truncated finite numbers, null/
     undefined to 0n.
   - `undefined`: `"undefined"`/`"null"`/`""`/`"0"`, 0, 0n, false, null/undefined.
   - `array`: a tuple (`prefixItems` or `items` array) converts items in place and never wraps; an
     array converts items via `items`; a single value wraps into a one-item array converted by
     `items`.
   - `object`: converts keys through `properties`, then all matching `patternProperties`, then
     `additionalProperties` only when unmatched; `undefined` properties are skipped.
   - a schema with no `type` and `properties`/`patternProperties` converts objects;
     with `items`/`prefixItems` converts arrays.
   Conversion follows `$ref` with cycle/memoization guards so recursive schemas convert deep
   values in linear time and leave unconvertible cycles unchanged (`coerce_recursive`,
   `coerce_recursive_json`, `coerce_scalar_recursive`, `coerce_nullable_array`).
3. **Primitive coercion by type.** Applied after conversions: `allOf` members, then `anyOf`/`oneOf`
   take a branch that already passes or the first branch whose primitive coercion passes; for a
   type string/array, if the value already matches one type in a multi-type union it stays,
   otherwise the first coercible type wins: number/integer parse non-empty trimmed numeric strings
   (integer requires integral), booleans to 1/0, null to 0; boolean accepts `"true"`/`"false"`,
   1/0, null -> false; string converts null to `""`, numbers/booleans to text; null accepts
   `""`/0/false. Then object properties/pattern/additional and array item schemas coerce recursively
   (`coerce_union`, `coerce_primitives`, `coerce_num_strings`, `coerce_boolean_strings`,
   `coerce_null_values`, `coerce_bigint_values`, `coerce_undefined_values`).

Where pass 2 and pass 3 disagree, pass 2 wins: `null` for a required string becomes `"null"` not
`""`, `""` for a number becomes 0, `"0"`/`"1"` booleans convert, `"42.1"` truncates, and an
optional null is dropped first (`schema_contracts.coerce_primitives`, `coerce_union`). Member
keywords across all passes: pattern matches take precedence over `additionalProperties`; tuple
items coerce by position; `patternProperties`/`additionalProperties` values drop optional nulls
but their own nulls are retained unless their schema is nullable
(`coerce_pattern_record`, `coerce_pattern_union`, `coerce_tuple`, `coerce_tuple_nulls`). `equal(a, b)` implements JSON/deep equality as used by
`const`, `enum` and `uniqueItems` (`schema_contracts.equal_suite`).

## TypeBox static schema support {#typebox-static}

TypeBox 1.x schemas are JSON Schema and compile directly; `pi-schema` does not import TypeBox.
The runtime contract adds `type: "bigint"` (arbitrary-precision integer values, bigint bounds and
multipleOf), `type: "undefined"` (only `undefined`, required-property presence semantics), and
ignores TypeBox's non-JSON `'~kind'` markers (`schema_contracts.bigint_union`, `bigint_errors`, `bigint_multiple_large`, `bigint_bounds_mixed`, `bigint_multiple_zero`, `bigint_multiple_fraction`, `undefined_required`, `undefined_union_required`, `undefined_optional`, `undefined_only`,
`bytes_schema`, `bytes_not_object`, `bytes_lengths`, `schema_suite` drafts 2020-12 and 7). Static TypeScript inference (`Static<S>`) maps
builder schemas and TypeBox `'~kind'` shapes to compile-time types without any runtime effect:
String->string, Number/Integer->number, Boolean->boolean, Null->null, BigInt->bigint,
Undefined->undefined, Unknown->unknown, Any->any, Literal->`const` type, Array->element array,
Object->object with optional `~optional` and readonly `~readonly` properties, Union->union of
`anyOf` branch types, Record->keyed record (`^...$` integer/number patterns give number keys,
others string), Enum->union of values, Tuple->element tuple, Unsafe->declared type; other kinds
(Iterator/Ref/Cyclic/Intersect/...) are unknown. The C# port keeps the runtime contract and
accepts TypeBox-shaped schemas, including `bigint`/`undefined` values and bigint bounds, through
the generic runtime value model (`schema_contracts.bigint_union`, `bigint_errors`, `bigint_multiple_large`, `bigint_bounds_mixed`, `bigint_multiple_zero`, `bigint_multiple_fraction`, `undefined_required`, `undefined_union_required`, `undefined_optional`, `undefined_only`, `bytes_schema`, `bytes_not_object`, `bytes_lengths`, and `SchemaTests`).
