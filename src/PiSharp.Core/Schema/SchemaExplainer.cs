using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace PiSharp.Core.Schema;

internal sealed class SchemaExplainer
{
    private readonly SchemaValidator _validator;
    private readonly object? _schema;
    private Dictionary<object, Dictionary<object, (string Path, List<ValidationError> Errors)>>? _memo;

    public SchemaExplainer(SchemaValidator validator)
    {
        _validator = validator;
        _schema = validator.Schema;
    }

    public List<ValidationError> Errors(object? value)
    {
        var output = new List<ValidationError>();
        try
        {
            Walk(_schema, _validator.Resolver.RootBase, value, "", output);
        }
        finally
        {
            _memo = null;
        }
        if (output.Count == 0) output.Add(new ValidationError("", "schema", "invalid"));
        return output;
    }

    private bool Ok(object? node, string baseUri, object? value) =>
        _validator.CheckNode(node, baseUri, value, new List<string>());

    private void Walk(object? node, string baseUri, object? value, string path, List<ValidationError> output)
    {
        if (node is bool b)
        {
            if (!b) output.Add(new ValidationError(path, "false", "no value is allowed here"));
            return;
        }
        if (node is not Dictionary<string, object?> obj) return;
        var bUri = _validator.Resolver.BaseFor(obj, baseUri);
        if (Ok(node, bUri, value)) return;
        var start = output.Count;
        void Push(string keyword, string message, string? at = null) =>
            output.Add(new ValidationError(at ?? path, keyword, message));
        if (_validator.Draft == "7" && SchemaValue.GetKeyword(obj, "$ref", out var draft7Ref) && draft7Ref is string draft7RefText)
        {
            WalkRef(draft7RefText, bUri, value, path, output);
            return;
        }
        if (SchemaValue.GetKeyword(obj, "type", out var typeKeyword))
        {
            var types = typeKeyword is List<object?> typeList ? typeList : new List<object?> { typeKeyword };
            var matches = false;
            foreach (var type in types)
                if (type is string name && SchemaChecks.TypeMatches(value, name)) { matches = true; break; }
            if (!matches)
            {
                var expected = string.Join(" or ", types.Select(ArrayJoinText));
                Push("type", $"expected {expected}, got {SchemaValue.JsTypeName(value)}");
                return;
            }
        }
        if (SchemaValue.GetKeyword(obj, "enum", out var enumValue) && enumValue is List<object?> enumValues &&
            !SchemaChecks.EnumMatches(enumValues, value))
            Push("enum", $"expected one of {ListValues(enumValues)}");
        if (SchemaValue.GetKeyword(obj, "const", out var constValue) && !SchemaChecks.ConstMatches(constValue, value))
            Push("const", $"expected {SchemaValue.JsonStringify(constValue)}");
        var typeName = SchemaValue.GetKeyword(obj, "type", out var rawType) && rawType is string rawTypeString ? rawTypeString : null;
        if (value is string text && typeName != "bytes") WalkString(obj, text, Push);
        if (value is byte[] bytes && typeName == "bytes") WalkBytes(obj, bytes, Push);
        if (value is double or BigInteger) WalkNumber(obj, value, Push);
        if (value is Dictionary<string, object?> objValue) WalkObject(obj, bUri, objValue, path, output, Push);
        if (value is List<object?> listValue) WalkArray(obj, bUri, listValue, path, output, Push);
        if (SchemaValue.GetKeyword(obj, "allOf", out var allOfValue) && allOfValue is List<object?> allOf)
            foreach (var branch in allOf) Walk(branch, bUri, value, path, output);
        if (SchemaValue.GetKeyword(obj, "anyOf", out var anyOfValue) && anyOfValue is List<object?> anyOf)
            WalkUnion(anyOf, bUri, value, path, output, false);
        if (SchemaValue.GetKeyword(obj, "oneOf", out var oneOfValue) && oneOfValue is List<object?> oneOf)
            WalkUnion(oneOf, bUri, value, path, output, true);
        if (SchemaValue.HasKeyword(obj, "not") &&
            Ok(SchemaValue.Keyword(obj, "not"), bUri, value))
            Push("not", "must not match the schema in not");
        if (SchemaValue.HasKeyword(obj, "if"))
        {
            var branch = Ok(SchemaValue.Keyword(obj, "if"), bUri, value)
                ? SchemaValue.Keyword(obj, "then")
                : SchemaValue.Keyword(obj, "else");
            if (branch is not SchemaUndefined) Walk(branch, bUri, value, path, output);
        }
        if (SchemaValue.GetKeyword(obj, "$ref", out var refValue) && refValue is string refText)
            WalkRef(refText, bUri, value, path, output);
        if (output.Count == start &&
            (SchemaValue.HasKeyword(obj, "unevaluatedProperties") || SchemaValue.HasKeyword(obj, "unevaluatedItems")))
            WalkUnevaluated(obj, bUri, value, path, output);
        if (output.Count == start && SchemaValue.GetKeyword(obj, "$dynamicRef", out var dynamicRef) && dynamicRef is string)
            Push("$dynamicRef", "does not match the dynamically referenced schema");
    }

    private static string ArrayJoinText(object? value) => value switch
    {
        null => "",
        SchemaUndefined => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => SchemaValue.JsNumberString(d),
        BigInteger i => i.ToString(CultureInfo.InvariantCulture),
        _ => SchemaValue.JsonStringify(value),
    };

    private void WalkRef(string reference, string baseUri, object? value, string path, List<ValidationError> output)
    {
        var target = _validator.Resolver.Resolve(reference, baseUri);
        if (target.Node is bool falseValue && !falseValue && _validator.Resolver.IsUnresolved(reference, baseUri))
        {
            output.Add(new ValidationError(path, "$ref", $"unresolved reference {reference}"));
            return;
        }
        if (target.Node is not Dictionary<string, object?> || value is not (Dictionary<string, object?> or List<object?> or byte[]))
        {
            Walk(target.Node, target.Base, value, path, output);
            return;
        }
        _memo ??= new Dictionary<object, Dictionary<object, (string, List<ValidationError>)>>(ReferenceEqualityComparer.Instance);
        if (!_memo.TryGetValue(target.Node, out var values))
        {
            values = new Dictionary<object, (string, List<ValidationError>)>(ReferenceEqualityComparer.Instance);
            _memo[target.Node] = values;
        }
        if (values.TryGetValue(value, out var known) && known.Path == path)
        {
            output.AddRange(known.Errors);
            return;
        }
        var errors = new List<ValidationError>();
        Walk(target.Node, target.Base, value, path, errors);
        values[value] = (path, errors);
        output.AddRange(errors);
    }

    private void WalkString(Dictionary<string, object?> node, string value, Action<string, string, string?> push)
    {
        var count = SchemaValue.CodePoints(value);
        if (SchemaValue.GetKeyword(node, "minLength", out var minValue) && minValue is double min && count < min)
            push("minLength", $"expected at least {SchemaValue.JsNumberString(min)} characters", null);
        if (SchemaValue.GetKeyword(node, "maxLength", out var maxValue) && maxValue is double max && count > max)
            push("maxLength", $"expected at most {SchemaValue.JsNumberString(max)} characters", null);
        if (SchemaValue.GetKeyword(node, "pattern", out var patternValue) && patternValue is string pattern &&
            !SchemaRegex.Compile(pattern).IsMatch(value))
            push("pattern", $"expected to match {pattern}", null);
        if (_validator.Formats is not null && SchemaValue.GetKeyword(node, "format", out var formatValue) &&
            formatValue is string formatName && _validator.Formats.TryGetValue(formatName, out var check) && !check(value))
            push("format", $"expected format {formatName}", null);
    }

    private static void WalkBytes(Dictionary<string, object?> node, byte[] value, Action<string, string, string?> push)
    {
        if (SchemaValue.GetKeyword(node, "minLength", out var minValue) && minValue is double min && value.Length < min)
            push("minLength", $"expected at least {SchemaValue.JsNumberString(min)} bytes", null);
        if (SchemaValue.GetKeyword(node, "maxLength", out var maxValue) && maxValue is double max && value.Length > max)
            push("maxLength", $"expected at most {SchemaValue.JsNumberString(max)} bytes", null);
    }

    private static void WalkNumber(Dictionary<string, object?> node, object value, Action<string, string, string?> push)
    {
        if (SchemaValue.GetKeyword(node, "minimum", out var minimum) && SchemaChecks.IsBound(minimum) &&
            SchemaChecks.LessThan(value, minimum))
            push("minimum", $"expected >= {FormatBound(minimum!)}", null);
        if (SchemaValue.GetKeyword(node, "maximum", out var maximum) && SchemaChecks.IsBound(maximum) &&
            SchemaChecks.GreaterThan(value, maximum))
            push("maximum", $"expected <= {FormatBound(maximum!)}", null);
        if (SchemaValue.GetKeyword(node, "exclusiveMinimum", out var xmin) && SchemaChecks.IsBound(xmin) &&
            SchemaChecks.LessOrEqual(value, xmin))
            push("exclusiveMinimum", $"expected > {FormatBound(xmin!)}", null);
        if (SchemaValue.GetKeyword(node, "exclusiveMaximum", out var xmax) && SchemaChecks.IsBound(xmax) &&
            SchemaChecks.GreaterOrEqual(value, xmax))
            push("exclusiveMaximum", $"expected < {FormatBound(xmax!)}", null);
        if (SchemaValue.GetKeyword(node, "multipleOf", out var mult) && SchemaChecks.IsBound(mult) &&
            !SchemaChecks.IsMultiple(value, mult))
            push("multipleOf", $"expected a multiple of {FormatBound(mult!)}", null);
    }

    private static string FormatBound(object bound) => bound switch
    {
        double d => SchemaValue.JsNumberString(d),
        BigInteger i => i.ToString(CultureInfo.InvariantCulture),
        _ => "",
    };

    private void WalkObject(Dictionary<string, object?> node, string baseUri, Dictionary<string, object?> value, string path,
        List<ValidationError> output, Action<string, string, string?> push)
    {
        var properties = SchemaValue.GetKeyword(node, "properties", out var propsValue) && propsValue is Dictionary<string, object?> p
            ? p : new Dictionary<string, object?>();
        var required = SchemaValue.GetKeyword(node, "required", out var reqValue) && reqValue is List<object?> reqList
            ? reqList : new List<object?>();
        foreach (var item in required)
        {
            if (item is not string key) continue;
            var hasOwn = value.TryGetValue(key, out var x);
            if (!hasOwn) x = SchemaUndefined.Value;
            var accepted = x is SchemaUndefined && properties.TryGetValue(key, out var propertySchema) &&
                Ok(propertySchema, baseUri, SchemaUndefined.Value);
            if (!hasOwn || (x is SchemaUndefined && !accepted))
                push("required", "missing", Pointer(path, key));
        }
        foreach (var (key, schema) in properties)
        {
            if (value.TryGetValue(key, out var x) && x is not SchemaUndefined)
                Walk(schema, baseUri, x, Pointer(path, key), output);
        }
        var patterns = SchemaValue.GetKeyword(node, "patternProperties", out var patsValue) && patsValue is Dictionary<string, object?> patsMap
            ? patsMap.Select(kv => (Regex: SchemaRegex.Compile(kv.Key), Schema: kv.Value)).ToList()
            : new List<(Regex Regex, object? Schema)>();
        var hasAdditional = SchemaValue.HasKeyword(node, "additionalProperties");
        var additional = SchemaValue.Keyword(node, "additionalProperties");
        foreach (var (key, item) in value)
        {
            var matched = properties.ContainsKey(key);
            foreach (var (regex, schema) in patterns)
            {
                if (!regex.IsMatch(key)) continue;
                matched = true;
                Walk(schema, baseUri, item, Pointer(path, key), output);
            }
            if (!matched && hasAdditional)
            {
                if (additional is bool b && !b) push("additionalProperties", "unknown field", Pointer(path, key));
                else Walk(additional, baseUri, item, Pointer(path, key), output);
            }
            if (SchemaValue.HasKeyword(node, "propertyNames") &&
                !Ok(SchemaValue.Keyword(node, "propertyNames"), baseUri, key))
                push("propertyNames", "invalid property name", Pointer(path, key));
        }
        var count = value.Count;
        if (SchemaValue.GetKeyword(node, "minProperties", out var minValue) && minValue is double min && count < min)
            push("minProperties", $"expected at least {SchemaValue.JsNumberString(min)} properties", null);
        if (SchemaValue.GetKeyword(node, "maxProperties", out var maxValue) && maxValue is double max && count > max)
            push("maxProperties", $"expected at most {SchemaValue.JsNumberString(max)} properties", null);
        var dependencies = new List<(string Key, object? Value)>();
        if (_validator.Draft != "7" && SchemaValue.GetKeyword(node, "dependentRequired", out var depReqValue) &&
            depReqValue is Dictionary<string, object?> depReq)
        {
            foreach (var (key, dep) in depReq) dependencies.Add((key, dep));
        }
        if (SchemaValue.GetKeyword(node, "dependencies", out var depsValue) && depsValue is Dictionary<string, object?> deps)
        {
            foreach (var (key, dep) in deps)
            {
                var index = dependencies.FindIndex(x => x.Key == key);
                if (index >= 0) dependencies[index] = (key, dep);
                else dependencies.Add((key, dep));
            }
        }
        foreach (var (key, dep) in dependencies)
        {
            if (!value.ContainsKey(key)) continue;
            if (dep is not List<object?> list)
            {
                Walk(dep, baseUri, value, path, output);
            }
            else
            {
                foreach (var requiredKey in list)
                {
                    var name = SchemaValidator.SchemaValuePropertyKey(requiredKey);
                    if (!value.ContainsKey(name)) push("dependentRequired", $"required when {key} is present", Pointer(path, name));
                }
            }
        }
        if (_validator.Draft != "7" && SchemaValue.GetKeyword(node, "dependentSchemas", out var depSchemasValue) &&
            depSchemasValue is Dictionary<string, object?> depSchemas)
        {
            foreach (var (key, schema) in depSchemas)
                if (value.ContainsKey(key)) Walk(schema, baseUri, value, path, output);
        }
    }

    private void WalkArray(Dictionary<string, object?> node, string baseUri, List<object?> value, string path,
        List<ValidationError> output, Action<string, string, string?> push)
    {
        List<object?> prefix;
        object? rest;
        var itemsPresent = SchemaValue.GetKeyword(node, "items", out var itemsValue);
        if (itemsPresent && itemsValue is List<object?> itemList)
        {
            prefix = itemList;
            rest = SchemaValue.Keyword(node, "additionalItems");
        }
        else
        {
            if (_validator.Draft != "7" && SchemaValue.GetKeyword(node, "prefixItems", out var prefixValue) &&
                prefixValue is List<object?> prefixList)
                prefix = prefixList;
            else prefix = new List<object?>();
            rest = itemsPresent ? itemsValue : SchemaValue.Undefined;
        }
        for (var i = 0; i < value.Count; i++)
        {
            var schema = i < prefix.Count ? prefix[i] : rest;
            if (schema is not SchemaUndefined) Walk(schema, baseUri, value[i], $"{path}/{i}", output);
        }
        if (SchemaValue.GetKeyword(node, "minItems", out var minValue) && minValue is double min && value.Count < min)
            push("minItems", $"expected at least {SchemaValue.JsNumberString(min)} items", null);
        if (SchemaValue.GetKeyword(node, "maxItems", out var maxValue) && maxValue is double max && value.Count > max)
            push("maxItems", $"expected at most {SchemaValue.JsNumberString(max)} items", null);
        if (SchemaValue.GetKeyword(node, "uniqueItems", out var uniqueValue) && uniqueValue is bool unique && unique &&
            !SchemaChecks.UniqueItems(value))
            push("uniqueItems", "expected unique items", null);
        if (SchemaValue.HasKeyword(node, "contains"))
        {
            var draft7 = _validator.Draft == "7";
            var containsMin = draft7 || NumberValue(node, "minContains") is not { } minC ? 1 : minC;
            var containsMax = draft7 || NumberValue(node, "maxContains") is not { } maxC ? double.PositiveInfinity : maxC;
            if (!ContainsCheck(SchemaValue.Keyword(node, "contains"), baseUri, containsMin, containsMax, value))
                push("contains", ContainsMessage(containsMin, containsMax), null);
        }
    }

    private static double? NumberValue(Dictionary<string, object?> node, string keyword) =>
        SchemaValue.GetKeyword(node, keyword, out var value) && value is double d ? d : null;

    private bool ContainsCheck(object? schema, string baseUri, double min, double max, List<object?> value)
    {
        var count = 0;
        foreach (var item in value)
            if (Ok(schema, baseUri, item) && ++count > max) return false;
        return count >= min;
    }

    private static string ContainsMessage(double min, double max)
    {
        if (double.IsPositiveInfinity(max))
            return $"expected at least {SchemaValue.JsNumberString(min)} matching {(min == 1 ? "item" : "items")}";
        if (min == 0)
            return $"expected at most {SchemaValue.JsNumberString(max)} matching {(max == 1 ? "item" : "items")}";
        return $"expected between {SchemaValue.JsNumberString(min)} and {SchemaValue.JsNumberString(max)} matching items";
    }

    private void WalkUnion(List<object?> branches, string baseUri, object? value, string path,
        List<ValidationError> output, bool exactlyOne)
    {
        var matches = branches.Count(branch => Ok(branch, baseUri, value));
        if (matches == 1 || (!exactlyOne && matches > 0)) return;
        var keyword = exactlyOne ? "oneOf" : "anyOf";
        if (matches > 1)
        {
            output.Add(new ValidationError(path, keyword, "matches more than one alternative"));
            return;
        }
        var tag = TagOf(branches, baseUri);
        if (tag is not null && value is Dictionary<string, object?> objValue)
        {
            var actual = objValue.TryGetValue(tag.Value.Key, out var x) ? x : SchemaUndefined.Value;
            var index = -1;
            for (var i = 0; i < tag.Value.Values.Count; i++)
                if (SchemaValue.StrictEqual(tag.Value.Values[i], actual)) { index = i; break; }
            if (index < 0)
            {
                output.Add(new ValidationError(Pointer(path, tag.Value.Key), keyword,
                    $"expected one of {ListValues(tag.Value.Values)}"));
            }
            else
            {
                Walk(branches[index], baseUri, value, path, output);
            }
            return;
        }
        List<ValidationError>? bestErrors = null;
        var bestDeclared = -1;
        foreach (var branch in branches)
        {
            var errors = new List<ValidationError>();
            Walk(branch, baseUri, value, path, errors);
            if (errors.Count == 0) continue;
            var declared = value is Dictionary<string, object?> obj ? DeclaredKeys(branch, baseUri, obj) : 0;
            var better = bestErrors is null || declared > bestDeclared ||
                (declared == bestDeclared && errors[0].Path.Length > bestErrors[0].Path.Length);
            if (better)
            {
                bestErrors = errors;
                bestDeclared = declared;
            }
        }
        if (bestErrors is not null) output.AddRange(bestErrors);
        else output.Add(new ValidationError(path, keyword, "matches no alternative"));
    }

    private int DeclaredKeys(object? schema, string baseUri, Dictionary<string, object?> value)
    {
        var node = schema is Dictionary<string, object?> schemaObj && SchemaValue.GetKeyword(schemaObj, "$ref", out var refValue) && refValue is string refText
            ? _validator.Resolver.Resolve(refText, _validator.Resolver.BaseFor(schemaObj, baseUri)).Node
            : schema;
        if (node is not Dictionary<string, object?> resolved || !SchemaValue.GetKeyword(resolved, "properties", out var propsValue) ||
            propsValue is not Dictionary<string, object?> properties)
            return 0;
        return value.Keys.Count(properties.ContainsKey);
    }

    private (string Key, List<object?> Values)? TagOf(List<object?> branches, string baseUri)
    {
        var resolved = new List<object?>();
        foreach (var branch in branches)
        {
            if (branch is Dictionary<string, object?> branchObj && SchemaValue.GetKeyword(branchObj, "$ref", out var refValue) && refValue is string refText)
                resolved.Add(_validator.Resolver.Resolve(refText, _validator.Resolver.BaseFor(branchObj, baseUri)).Node);
            else resolved.Add(branch);
        }
        if (resolved.Count == 0) return null;
        if (resolved[0] is not Dictionary<string, object?> first ||
            !SchemaValue.GetKeyword(first, "properties", out var firstPropsValue) ||
            firstPropsValue is not Dictionary<string, object?> firstProps)
            return null;
        foreach (var key in firstProps.Keys)
        {
            var values = new List<object?>();
            var primitive = true;
            foreach (var item in resolved)
            {
                object? tagValue = SchemaUndefined.Value;
                if (item is Dictionary<string, object?> schemaObj &&
                    SchemaValue.GetKeyword(schemaObj, "properties", out var propsValue) &&
                    propsValue is Dictionary<string, object?> props &&
                    props.TryGetValue(key, out var tagSchema) &&
                    tagSchema is Dictionary<string, object?> tagObj &&
                    SchemaValue.GetKeyword(tagObj, "const", out var constValue))
                    tagValue = constValue;
                if (tagValue is SchemaUndefined || tagValue is Dictionary<string, object?> or List<object?> or byte[])
                {
                    primitive = false;
                    break;
                }
                if (values.Any(existing => SchemaValue.StrictEqual(existing, tagValue) ||
                    (existing is double ea && tagValue is double eb && double.IsNaN(ea) && double.IsNaN(eb))))
                {
                    primitive = false;
                    break;
                }
                values.Add(tagValue);
            }
            if (primitive) return (key, values);
        }
        return null;
    }

    private void WalkUnevaluated(Dictionary<string, object?> node, string baseUri, object? value, string path, List<ValidationError> output)
    {
        var rest = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, item) in node)
            if (key is not ("unevaluatedProperties" or "unevaluatedItems" or "$id")) rest[key] = item;
        var annotations = new Annotations();
        _validator.CheckAnnotating(rest, baseUri, value, annotations, new List<string>());
        if (value is Dictionary<string, object?> obj && SchemaValue.HasKeyword(node, "unevaluatedProperties") && !annotations.AllProps)
        {
            var schema = SchemaValue.Keyword(node, "unevaluatedProperties");
            foreach (var (key, item) in obj)
            {
                if (annotations.Props?.Contains(key) == true) continue;
                if (schema is bool b && !b)
                    output.Add(new ValidationError(Pointer(path, key), "unevaluatedProperties", "unknown field"));
                else Walk(schema, baseUri, item, Pointer(path, key), output);
            }
        }
        if (value is List<object?> list && SchemaValue.HasKeyword(node, "unevaluatedItems") && !annotations.AllItems)
        {
            var schema = SchemaValue.Keyword(node, "unevaluatedItems");
            for (var i = annotations.Items; i < list.Count; i++)
            {
                if (annotations.Indexes?.Contains(i) == true) continue;
                if (schema is bool b && !b)
                    output.Add(new ValidationError($"{path}/{i}", "unevaluatedItems", "unexpected item"));
                else Walk(schema, baseUri, list[i], $"{path}/{i}", output);
            }
        }
    }

    private static string ListValues(List<object?> values)
    {
        const int listed = 20;
        if (values.Count <= listed) return SchemaValue.JsonStringify(values);
        var json = SchemaValue.JsonStringify(values.Take(listed).ToList());
        return $"{json[..^1]}, ... and {values.Count - listed} more]";
    }

    private static string Pointer(string path, string key) =>
        $"{path}/{key.Replace("~", "~0").Replace("/", "~1")}";
}
