using System.Numerics;
using PiSharp.Core.Schema;
using Xunit;

namespace PiSharp.Core.Tests;

public sealed class SchemaTests
{
    [Fact]
    public void CompileReportsErrorsAndValidates()
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["path"] = new Dictionary<string, object?> { ["type"] = "string" },
                ["offset"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1d },
            },
            ["required"] = new List<object?> { "path" },
            ["additionalProperties"] = false,
        };
        var validator = JsonSchema.Compile(schema);
        Assert.True(validator.Check(new Dictionary<string, object?> { ["path"] = "a.ts" }));
        var errors = validator.Errors(new Dictionary<string, object?>
        {
            ["offset"] = 0d, ["extra"] = true,
        });
        Assert.Equal(
            [
                new ValidationError("/path", "required", "missing"),
                new ValidationError("/offset", "minimum", "expected >= 1"),
                new ValidationError("/extra", "additionalProperties", "unknown field"),
            ],
            errors);
    }

    [Fact]
    public void CustomFormatsAndSubsetOptionsWork()
    {
        var options = new SchemaCompileOptions
        {
            Formats = new Dictionary<string, Func<string, bool>>
            {
                ["even-digits"] = value => value.Length % 2 == 0,
            },
        };
        var validator = JsonSchema.Compile(new Dictionary<string, object?> { ["type"] = "string", ["format"] = "even-digits" }, options);
        Assert.True(validator.Check("abcd"));
        Assert.False(validator.Check("abc"));
        Assert.Single(validator.Errors("abc"));
    }

    [Fact]
    public void MalformedSchemaAndUnresolvedRefThrow()
    {
        var malformed = Assert.Throws<InvalidOperationException>(() =>
            JsonSchema.Compile(new Dictionary<string, object?>
            {
                ["properties"] = new Dictionary<string, object?> { ["a"] = 1d },
            }));
        Assert.Contains("must be an object or a boolean", malformed.Message);
        var unresolved = Assert.Throws<InvalidOperationException>(() =>
            JsonSchema.Compile(new Dictionary<string, object?> { ["$ref"] = "#/$defs/missing" }));
        Assert.Contains("Unresolved $ref", unresolved.Message);
    }

    [Fact]
    public void CoercionCopiesOnlyChangedPaths()
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["a"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["b"] = new Dictionary<string, object?> { ["type"] = "array", ["items"] = new Dictionary<string, object?> { ["type"] = "number" } },
                    },
                },
                ["c"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["d"] = new Dictionary<string, object?> { ["type"] = "number" },
                    },
                },
            },
        };
        var validator = JsonSchema.CompileCoercing(schema);
        var unchanged = new Dictionary<string, object?> { ["b"] = new List<object?> { 1d, 2d } };
        var value = new Dictionary<string, object?>
        {
            ["a"] = unchanged,
            ["c"] = new Dictionary<string, object?> { ["d"] = "1" },
        };
        var coerced = (Dictionary<string, object?>)validator.Coerce(value)!;
        Assert.NotSame(value, coerced);
        Assert.Same(unchanged, coerced["a"]);
        Assert.NotSame(value["c"], coerced["c"]);
        Assert.Equal("1", (string?)((Dictionary<string, object?>)value["c"]!)["d"]);
        Assert.Equal(1d, ((Dictionary<string, object?>)coerced["c"]!)["d"]);
        Assert.Same(coerced, validator.Coerce(coerced));
    }

    [Fact]
    public void TypeBoxBigintAndUndefinedSchemasWork()
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["metric"] = new Dictionary<string, object?>
                {
                    ["anyOf"] = new List<object?>
                    {
                        new Dictionary<string, object?> { ["type"] = "bigint", ["minimum"] = BigInteger.Zero },
                        new Dictionary<string, object?> { ["type"] = "null" },
                    },
                },
                ["principalId"] = new Dictionary<string, object?> { ["type"] = "undefined" },
            },
            ["required"] = new List<object?> { "metric", "principalId" },
            ["additionalProperties"] = false,
        };
        var validator = JsonSchema.Compile(schema);
        Assert.True(validator.Check(new Dictionary<string, object?>
        {
            ["metric"] = BigInteger.Parse("123456789012345678901234567890"),
            ["principalId"] = SchemaValue.Undefined,
        }));
        Assert.False(validator.Check(new Dictionary<string, object?> { ["metric"] = BigInteger.MinusOne, ["principalId"] = SchemaValue.Undefined }));
        Assert.False(validator.Check(new Dictionary<string, object?> { ["metric"] = null }));
    }

    [Fact]
    public void BuildersProducePlainSchemaObjects()
    {
        var schema = SchemaBuilders.Obj(new Dictionary<string, object?>
        {
            ["path"] = SchemaBuilders.Str(new Dictionary<string, object?> { ["description"] = "File path", ["minLength"] = 1d }),
            ["offset"] = SchemaBuilders.Opt(SchemaBuilders.Int(new Dictionary<string, object?> { ["minimum"] = 1d })),
            ["mode"] = SchemaBuilders.OneOf(new object?[] { "read", "write" }),
        });
        Assert.True(JsonSchema.Equal(schema, new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["path"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "File path", ["minLength"] = 1d },
                ["offset"] = new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1d },
                ["mode"] = new Dictionary<string, object?> { ["enum"] = new List<object?> { "read", "write" } },
            },
            ["required"] = new List<object?> { "path", "mode" },
            ["additionalProperties"] = false,
        }));
        var compiled = JsonSchema.Compile(schema);
        Assert.True(compiled.Check(new Dictionary<string, object?> { ["path"] = "a", ["mode"] = "read" }));
        Assert.False(compiled.Check(new Dictionary<string, object?> { ["path"] = "", ["mode"] = "read" }));
    }
}
