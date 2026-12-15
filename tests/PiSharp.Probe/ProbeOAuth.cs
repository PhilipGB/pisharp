using System.Text.Json.Nodes;
using PiSharp.Core.Auth;
using PiSharp.Core.Json;

static class ProbeOAuth
{
    private sealed class ScriptedTransport : IOAuthTransport
    {
        private readonly Queue<JsonObject> _responses;
        public List<JsonObject> Requests { get; } = new();
        public ScriptedTransport(IEnumerable<JsonObject>? responses) =>
            _responses = new Queue<JsonObject>(responses ?? Enumerable.Empty<JsonObject>());

        public Task<OAuthResponse> SendAsync(OAuthRequest request, CancellationToken ct)
        {
            var headers = new JsonObject();
            foreach (var (k, v) in request.Headers.OrderBy(kv => kv.Key.ToLowerInvariant(), StringComparer.Ordinal))
                headers[k.ToLowerInvariant()] = v;
            Requests.Add(new JsonObject
            {
                ["method"] = request.Method,
                ["url"] = request.Url,
                ["headers"] = headers,
                ["body"] = request.Body is null ? null : JsonValue.Create(request.Body),
            });
            var spec = _responses.Count > 0 ? _responses.Dequeue() : new JsonObject { ["status"] = 500, ["body"] = "no scripted response" };
            if (PiJson.Str(spec, "error") is { } err) throw new InvalidOperationException(err);
            var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (PiJson.Obj(spec, "headers") is { } hs)
                foreach (var (k, v) in hs)
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var sv)) respHeaders[k] = sv;
            string body;
            if (spec.ContainsKey("json")) body = PiJson.Stringify(spec["json"]?.DeepClone());
            else body = PiJson.Str(spec, "body") ?? "";
            return Task.FromResult(new OAuthResponse
            {
                Status = (int)(PiJson.Long(spec, "status") ?? 500),
                StatusText = PiJson.Str(spec, "statusText") ?? "",
                Body = body,
                Headers = respHeaders,
            });
        }
    }

    private static JsonObject MetaJson(OAuthAuthDefinition def)
    {
        var o = new JsonObject { ["name"] = def.Name, ["isSubscription"] = def.IsSubscription };
        if (def.LoginLabel is not null) o["loginLabel"] = def.LoginLabel;
        if (def.SignedInLabel is not null) o["signedInLabel"] = def.SignedInLabel;
        return o;
    }

    private static JsonObject AuthJson(OAuthResolvedAuth? auth)
    {
        var o = new JsonObject();
        if (auth is null) return o;
        if (auth.ApiKey is not null) o["apiKey"] = auth.ApiKey;
        if (auth.BaseUrl is not null) o["baseUrl"] = auth.BaseUrl;
        if (auth.Headers is not null)
        {
            var h = new JsonObject();
            foreach (var (k, v) in auth.Headers) h[k] = v;
            o["headers"] = h;
        }
        return o;
    }

    private static JsonObject RunTry(Action action, List<JsonObject>? requests = null)
    {
        try { action(); return new JsonObject { ["ok"] = true }; }
        catch (Exception ex)
        {
            var o = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            if (requests is not null) o["requests"] = new JsonArray(requests.Select(r => (JsonNode?)r.DeepClone()).ToArray());
            return o;
        }
    }

    public static async Task<JsonNode> RunAsync(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind") ?? "";
            var provider = PiJson.Str(c, "provider") ?? "";
            var result = new JsonObject();
            if (kind == "meta")
            {
                var def = OAuthRuntime.GetDefinition(provider);
                result = new JsonObject
                {
                    ["ok"] = true,
                    ["value"] = def is null ? null : MetaJson(def),
                };
            }
            else if (kind == "toAuth")
            {
                var cred = PiJson.Obj(c, "credential") ?? new JsonObject();
                try
                {
                    var auth = OAuthRuntime.ToAuth(provider, cred);
                    result = new JsonObject { ["ok"] = true, ["value"] = AuthJson(auth) };
                }
                catch (Exception ex) { result = new JsonObject { ["ok"] = false, ["error"] = ex.Message }; }
            }
            else if (kind == "refresh")
            {
                var cred = (JsonObject)(PiJson.Obj(c, "credential") ?? new JsonObject()).DeepClone();
                var responses = (PiJson.Arr(c, "responses") ?? new JsonArray()).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
                var envOverrides = PiJson.Obj(c, "env");
                var transport = new ScriptedTransport(responses);
                long now = PiJson.Long(c, "nowMs") ?? 1700000000000L;
                var overrides = new OAuthOverrides
                {
                    NowMs = () => now,
                    Env = key => PiJson.Str(envOverrides, key) ?? Environment.GetEnvironmentVariable(key),
                    Transport = transport,
                };
                try
                {
                    var updated = await OAuthRuntime.RefreshAsync(provider, cred, overrides);
                    result = new JsonObject
                    {
                        ["ok"] = true,
                        ["value"] = updated,
                        ["requests"] = new JsonArray(transport.Requests.Select(r => (JsonNode?)r.DeepClone()).ToArray()),
                    };
                }
                catch (Exception ex)
                {
                    result = new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = ex.Message,
                        ["requests"] = new JsonArray(transport.Requests.Select(r => (JsonNode?)r.DeepClone()).ToArray()),
                    };
                }
            }
            else if (kind == "resolve")
            {
                var cred = (JsonObject?)PiJson.Obj(c, "credential")?.DeepClone();
                var responses = (PiJson.Arr(c, "responses") ?? new JsonArray()).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
                var envOverrides = PiJson.Obj(c, "env");
                var transport = new ScriptedTransport(responses);
                long now = PiJson.Long(c, "nowMs") ?? 1700000000000L;
                var store = new OAuthCredentialStore();
                if (cred is not null) await store.ModifyAsync(provider, _ => Task.FromResult<JsonObject?>((JsonObject)cred.DeepClone()));
                var overrides = new OAuthOverrides
                {
                    NowMs = () => now,
                    Env = key => PiJson.Str(envOverrides, key) ?? Environment.GetEnvironmentVariable(key),
                    Transport = transport,
                    MinOAuthValidityMs = PiJson.Long(c, "minValidityMs"),
                };
                JsonObject? authValue = null;
                string? error = null;
                var calls = (int)(PiJson.Long(c, "calls") ?? 1);
                try
                {
                    for (var i = 0; i < calls; i++)
                    {
                        var auth = await OAuthRuntime.ResolveAsync(store, provider, overrides);
                        authValue = auth is null ? null : AuthJson(auth);
                    }
                }
                catch (Exception ex) { error = ex.Message; }
                var finalStored = await store.ReadAsync(provider);
                result = new JsonObject
                {
                    ["ok"] = error is null,
                };
                if (error is not null) result["error"] = error;
                else result["value"] = authValue;
                result["stored"] = finalStored;
                result["requests"] = new JsonArray(transport.Requests.Select(r => (JsonNode?)r.DeepClone()).ToArray());
            }
            result["name"] = name;
            cases.Add(result);
        }
        return new JsonObject { ["cases"] = cases };
    }
}
