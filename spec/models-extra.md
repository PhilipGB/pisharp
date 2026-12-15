# Additional models: images and classifiers

Matrix row: **AI-023**. Fixtures: `models_extra_catalog`, `models_extra_images`,
`models_extra_classifiers`. Source: `packages/ai/src/images.ts`,
`packages/ai/src/image-models.ts`, `packages/ai/src/api/typesafe-system-one.ts`,
`packages/ai/src/api/openai-decisions.ts`, `packages/ai/src/api/pi-decision.ts`,
`packages/ai/src/api/cloudflare-workers-ai-system-one.ts`, `packages/ai/src/api/llama-cpp-classify.ts`,
`packages/ai/src/api/openrouter-images.ts`, `packages/ai/src/api/openrouter-chat-images.ts`,
`packages/ai/src/api/pi-image.ts`, `packages/ai/src/api/json-request.ts`,
`packages/ai/src/models.ts`, `packages/ai/src/providers/all.ts`.

## Model discriminants and catalogs

Every model entry has a `type` discriminant: absent or `"chat"` is a chat model; `"image"` is an
image-generation model; `"classifier"` is a structured classifier model. Type checks are narrowed by
model type, never by API string alone. Identifier `(provider, id)` pairs are unique per type, so a
provider may expose chat, image and classifier entries with the same `id` (`models_extra_catalog`,
AI-023).

Built-in catalog accessors return frozen entries in generated catalog order:

- `getBuiltinProviders()` returns the generated provider-key list.
- `getBuiltinModels(provider)`, `getBuiltinImageModels(provider)`,
  `getBuiltinClassifierModels(provider)` return the provider's entries of that type, or `[]` for an
  unknown provider/type combination.
- `getBuiltinModel`, `getBuiltinImageModel`, `getBuiltinClassifierModel` return one entry or
  `undefined`.
- `getAllBuiltinModels(provider)` returns chat models, then image models, then classifier models.
- Legacy image helpers `getImageProviders()`, `getImageModel(provider, id)` and
  `getImageModels(provider)` expose the same built-in image entries and skip providers without image
  models.

Entry fields are preserved from the generated catalog, including image `output` modalities
(`"text"`/`"image"`), classifier `contextWindow`/`compat`, costs (`input`, `output`, `cacheRead`,
`cacheWrite`, `imageOutput`, `tiers`), `headers`, `inputLimits` and catalog-specific metadata.

The runtime model collection (`Models` / `ModelRuntime`) exposes:

- `getProviders()`, `getModels(provider?)` and `getModel(provider, id)` for chat models only.
- `getModelsOfType(type, provider?)` and `getModelOfType(type, provider, id)` for one type.
- `getAllModels(provider?)` for every type.
- `getAvailable(provider?)`, `getAvailableOfType(type, provider?)` and `getAllAvailable(provider?)`
  for models whose provider has configured credentials.
- `generateImages(model, context, options?)` and `classify(model, context, options?)`; both never
  reject. Unknown providers, invalid model types, unsupported operations, missing/invalid
  credentials and API errors become error results.

Availability filters are credential-specific (`models_extra_catalog`, AI-023):

- OpenAI: stored OAuth (ChatGPT subscription) credentials hide classifier models from available
  lists; chat models remain available. API-key credentials keep both.
- GitHub Copilot: OAuth credentials may record `availableModelIds` and
  `availableClassifierModelIds`. When a list is a valid string array, models of the corresponding
  type (chat for `availableModelIds`, classifier for `availableClassifierModelIds`; image uses the
  chat list) are filtered to those IDs. Missing or malformed lists do not filter.
- Cloudflare Workers AI requires both an API key and `CLOUDFLARE_ACCOUNT_ID` (credential env or
  ambient env). Missing either leaves the provider unconfigured and yields no available models.
- A stored credential owns its provider; ambient/model configuration fallback is not used when a
  stored credential exists.

Controllers resolve media auth like chat auth: explicit `options.apiKey` overrides stored/ambient
auth; `options.env` overlays ambient env for that request; provider headers and authHeader are
merged, then model headers, then request headers (case-insensitive, later wins, `null` suppresses).
The resolved auth `baseUrl` replaces the model `baseUrl`. OpenCode targets add
`x-opencode-session` when `sessionId` is present.

## Shared JSON request and error rules

Image and classifier JSON APIs send `POST` with JSON body and merge headers from: identity
(`User-Agent` detailed `pi/<version> (<platform>; <runtime>/<runtime version>; <arch>)`),
defaults (`authorization: Bearer <apiKey>` when a key is present, `content-type: application/json`),
model headers, and request headers. Header names merge case-insensitively; a `null` request header
suppresses the same name from earlier sources.

Unless an API overrides it, requests retry up to 2 times (`maxRetries`), with a fresh timeout per
attempt when `timeoutMs` is set. Retryable failures are HTTP status 408, 409, 429 or `>= 500`
(overridable by `x-should-retry: true|false`), and timeout errors. HTTP 504 is not retried for
OpenAI Decisions. Retry delays honor `retry-after-ms` and `retry-after` (seconds or HTTP date); a
delay above `maxRetryDelayMs` (default 60000, 0 disables) fails with
`Server requested <ceil seconds>s retry delay (max: <ceil max>s). <error message>`. Successful and
failing responses invoke `onResponse({status, headers})` before the body is read, including every
retry attempt. `onPayload(payload, model)` may replace the body before the first attempt.

Missing API key (for APIs that require one) is `No API key for provider: <provider>`. HTTP failures
throw with message `<label> returned <status>` and carry status/headers/body. Error display
normalization trims and truncates the body to 4000 characters; formatting with prefix `P` yields
`P (<status>): <body>`, or `<message>` when no status/body exists. Timeout errors use
`Request timed out after <timeoutMs>ms`. Abortion sets `stopReason` to `"aborted"`; other failures
set `"error"` and `errorMessage` (`models_extra_images`, `models_extra_classifiers`, AI-023).

Provider-derived response headers and response bodies are parsed as JSON; malformed JSON and
stream-body failures are returned as error results.

## Image generation APIs

An image result has shape `{api, provider, model, output: [...], stopReason, timestamp, usage?,
responseId?, errorMessage?}`. `output` blocks are `{type: "text", text}` or
`{type: "image", mimeType, data}`. `stopReason` is `"stop"`, `"error"`, or `"aborted"`.

The global `generateImages` dispatches through the image API registry
(`openrouter-chat-images`, `openrouter-images`) and throws
`No API provider registered for api: <api>` for unregistered APIs. Provider routing dispatches
images by provider and API:

- `openrouter`: `openrouter-chat-images`, `openrouter-images`
- `radius`: `pi-image`

Providers without dedicated image support fail at the collection boundary with
`Provider <provider> does not support image generation`; a known provider lacking the model's API
returns `Provider <provider> has no image generation implementation for "<api>"`.

### OpenRouter Images (`openrouter-images`)

POST `<baseUrl>/images` with body:

- `model`: model id
- `prompt`: concatenates text input blocks with `"\n\n"`, survives unicode sanitization, trims
  surrounding whitespace; empty prompt throws `Image generation request requires a text prompt`
- `response_format`: `"b64_json"`
- `aspect_ratio` when non-empty aspect ratio option; `resolution` when non-empty size option
- `input_references`: array of `{type: "image_url", image_url: {url: "data:<mimeType>;base64,<data>"}}`
  for image input blocks, omitted when empty

Default retries are 0. Usage parsing computes tokens from `prompt_tokens`,
`completion_tokens`, `prompt_tokens_details.cached_tokens/cache_write_tokens` (cache writes are
split out of cached tokens), `completion_tokens_details.reasoning_tokens` (always recorded,
default 0) and `image_tokens` (recorded only when reported as a finite non-negative number).
`totalTokens` is the greater of computed input+output+cache and reported `total_tokens`. Cost is
computed from catalog rates and overwritten by provider accounting: `is_byok: false` trusts
`usage.cost` with `totalFromProvider: true`; when `is_byok` is absent this endpoint's image API
accepts a direct non-negative finite `usage.cost` (also trusted). A response error object yields
`errorMessage` (`message` trimmed when non-empty, else `Provider error (<code>)`).

A non-record response fails `Provider returned an unexpected response`; empty/missing `data` fails
`Provider returned no images`. Each data item with non-empty base64 `b64_json` yields an image:
data URLs matching `^data:([^;]+);base64,(.+)$` become `{type:"image", mimeType, data}`; otherwise
the trimmed string `media_type` is required (missing fails
`Provider returned an image without a media type`). No usable inline images fails
`Provider returned no inline image data`. On success `output` is the image list
(`models_extra_images`, AI-023).

### OpenRouter Chat Images (`openrouter-chat-images`)

POST `<baseUrl>/chat/completions` with:

- `model`, `stream: false`
- `messages: [{role: "user", content: [...]}]` where text blocks become `{type:"text", text}`
  (unicode-sanitized) and image blocks become `{type:"image_url", image_url:{url: dataURL}}`
- `modalities`: `["image","text"]` if the model's `output` includes `"text"`, else `["image"]`
- `image_config`: `{aspect_ratio?, image_size?}` from non-empty `aspectRatio` / `size`, omitted when
  empty

Default retries are 0. Parsing records non-empty string `id` as `responseId`, parses OpenRouter
usage (same split rules; `imageOutput` omitted when unreported; cost overwritten only when
`is_byok` is a boolean and applicable), then requires a first choice. Missing choice fails with
the OpenRouter error message if any, else `Provider returned no choices`. Choice error takes
precedence over top-level error; both use the OpenRouter error parser. Non-empty `finish_reason`
other than `"stop"`/`"end"` fails `Provider finish_reason: <reason>`, appending
` (native_finish_reason: <native>)` when `native_finish_reason` is a non-empty string different from
`finish_reason`. Non-empty `message.content` pushes a text block. `message.images` entries with a
string `image_url`, or object `image_url.url`, push parsed data-URL images. Missing/invalid data
items are skipped (`models_extra_images`, AI-023).

### Pi Image (`pi-image`)

POST `<baseUrl>/image` with body `{model, context: {input}, options?}` where options contains only
present `aspectRatio`, `size`, `sessionId`, `metadata` fields. `api` must be `"pi-image"` else
`Unsupported image API: <api>`. Input images for a model whose `input` lacks `"image"` fail
`Pi Image model <id> does not support image input` before any request. Default retries are 2.

Response must be a record; non-empty string `responseId` is recorded; canonical `usage` parsing:
present numeric `input`/`output` or finite `cost.total` makes usage. Tokens use finite
non-negative values; `totalTokens` trusts reported finite non-negative value else sums input,
output, cacheRead, cacheWrite; optional `reasoning`/`imageOutput` appear only when reported finite
non-negative. Provider cost (`cost.total` finite) copies `input`, `output`, `cacheRead`,
`cacheWrite`, `total` and optional boolean `totalFromProvider`; otherwise catalog cost is computed.
`output` must be an array of text blocks (`text` string) or image blocks (non-empty `data` and
`mimeType` strings); malformed blocks fail with
`Pi Image returned an invalid output block at index <i>` / `invalid text block` / `invalid image
block` / `unknown output block type`, then result output is reset to `[]`. Error prefix is
`Pi Image error` (`models_extra_images`, AI-023).

## Classifier APIs

A classifier result has shape `{api, provider, model, answers, stopReason, timestamp, usage?,
responseId?, errorMessage?}` where `stopReason` is `"stop" | "error" | "aborted"`. Questions in a
context are ordered map entries:

- `{type:"choice", instructions, criteria: {key: description}}` -> answer
  `{type:"choice", choice, probabilities: {key: number}, confidence}`
- `{type:"score", instructions, criteria: [label,...]}` -> answer
  `{type:"score", score, confidence}`
- `{type:"bool", instructions, criteria: {true, false}}` -> answer
  `{type:"bool", probability}`

Missing/malformed answers fail the result while retaining any already parsed usage (billed usage
is reported before answer validation). `responseId` comes from provider response when non-empty.
Classifier input images on a model whose `input` lacks `"image"` are rejected at the collection
boundary as `Model <provider>/<id> does not accept image input` before calling the provider.

`parseClassifierUsage` for `{input_tokens, output_tokens, input_tokens_details}` returns
`undefined` when both token fields are absent. Non-numeric/negative tokens become 0;
`input_tokens_details.cached_tokens` becomes `cacheRead`, clamped to total input, and
`cache_write_tokens` becomes `cacheWrite`, clamped to remaining input; `input` is the remainder;
`totalTokens = input_tokens + output_tokens`; cost is calculated from catalog rates.

### TypeSafe System One (`typesafe-system-one`)

Serves TypeSafe and OpenRouter-compatible endpoints. Request URL is
`<baseUrl>/systemone`; body is `{model: id, state, questions, assets?, images?}`. Public `bool`
questions map to wire type `"noul"`; other fields are copied. Responses must be a record with
`id?`, `usage?`, `answers`; answers map `choice` (string choice, probabilities object with required
finite numbers, confidence number), `score` (score and confidence finite numbers), and `noul`
(probability from field `noul`). Optional `id` string becomes `responseId`. `usage` is parsed via
`parseClassifierUsage`; for OpenRouter models (`provider === "openrouter"` or baseUrl contains
`openrouter.ai`) OpenRouter reported cost accounting is applied to the parsed usage. Error prefix
is `System One API error` (`models_extra_classifiers`, AI-023).

Image input compatibility (`SystemOneCompat`):

- default `imageInput`: `"state-image-urls"` with no opt-in header when OpenRouter model; otherwise
  `"assets"` with `TypeSafe-Danger-Zone-Images: true`.
- `model.compat.imageInput` and `model.compat.sendImageOptInHeader` override each field
  independently (nullish fallback).
- `"assets"` accepts only PNG/JPEG; names `<image-1>`, `<image-2>`, ... placed before the original
  state in `state: [names..., state]`, with `assets` map
  `{type:"image", format:"png"|"jpeg", data_base64}`. Unsupported mime fails
  `<label> accepts PNG and JPEG images for <id>, got <mime>`.
- `"images"` accepts PNG/JPEG/WebP up to 4; sends `images: ["data:<mime>;base64,<data>", ...]`
  and keeps state unchanged. Violations fail
  `<label> accepts at most 4 images for <id>, got <n>` or
  `<label> accepts PNG, JPEG, and WebP images for <id>, got <mime>`.
- `"state-image-urls"` prepends `{type:"image_url", image_url:{url:dataURL}}` parts to the state.

All image validation happens before sending. Opt-in header merges over request headers.

### Cloudflare Workers AI System One (`cloudflare-workers-ai-system-one`)

Uses the same System One classifier engine with label `Cloudflare Workers AI`, URL
`<baseUrl>/run` (after the provider resolves `{CLOUDFLARE_ACCOUNT_ID}` and
`{CLOUDFLARE_GATEWAY_ID}` placeholders from request env), and body `{model: id, input: request}`.
Default image form is `"images"` for ids starting with `@cf/cloudflare/clef`, else `"assets"`, with
no opt-in header; `compat.imageInput` overrides before the id check.

Response envelope: non-record fails `Cloudflare Workers AI returned an unexpected response`.
`success: false` fails with `Cloudflare Workers AI error: <messages joined by "; ">` when
`errors` contains string messages, else `Cloudflare Workers AI request failed`. `result` must be a
record. If it has an `answers` key it is the output directly; otherwise `result.state` must equal
`"Completed"` (else `Cloudflare Workers AI run did not complete (state: <state>)`) and
`result.result` must be a record used as output (`models_extra_classifiers`, AI-023).

### OpenAI Decisions (`openai-decisions`)

POST `<baseUrl>/decisions` with `{model, input, questions}`. Wire questions:

- choice -> `{type:"choice", name, instructions, choices:[{value, description?}]}` (empty
  description omitted)
- score -> `{type:"score", name, instructions, levels:[{label}]}`
- bool -> `{type:"predicate", name, instructions}` with `True means: <true>` and
  `False means: <false>` lines appended to instructions when non-empty, separated by `\n\n`.

`input` is the JSON text of `context.state` when no images. With images it is one user message
whose content starts with `{type:"input_text", text: state}` followed by
`{type:"input_image", image_url: dataURL}` parts. More than 128 images fail
`OpenAI Decisions accepts at most 128 images, got <n>` before sending. Temperature is ignored.
HTTP 504 is never retried and produces exactly:
`OpenAI Decisions error (504): the request timed out at the gateway. Very large inputs (above
roughly 600K tokens) currently exceed its time limit.` Other HTTP failures format with prefix
`OpenAI Decisions error`.

Responses must be an object with `answers` array (matched by `name`, later duplicates win) and
optional usage. A `refusal` answer fails `OpenAI Decisions refused to answer <id>`; missing answer
fails `OpenAI Decisions did not return an answer for <id>`; wrong answer type fails
`did not return a choice/score/predicate answer for <id>`. Choice probabilities are an array of
`{value, probability}` records, failures report `invalid probabilities for <id>`. Required numbers
fail `<label> returned an invalid <field>`. Question ids including `__proto__` are preserved as own
keys. Result answers reset to `{}` on failure but parsed usage is retained
(`models_extra_classifiers`, AI-023).

### Pi Decision (`pi-decision`)

POST `<baseUrl>/decision` with `{model, context: {state, images?, questions}, options?: {sessionId?}}`;
`images` only included when non-empty and must be supported by model input (else
`Pi Decision model <id> does not support image input`). `api` must be `"pi-decision"` else
`Unsupported classifier API: <api>`. Non-empty string `responseId` recorded; canonical `usage`
parsed with Pi usage rules above; HTTP failures format with prefix `Pi Decision error`.

Answers are a record keyed by question id, parsed in context question order:

- choice requires `type:"choice"`, string `choice` present in `criteria` (else
  `unknown choice "<choice>" for <id>`), probabilities record whose keys must all exist in
  `criteria` (else `unknown choice "<key>" in probabilities for <id>`), and each probability and
  `confidence` in unit interval `[0,1]` (else `out-of-range probability/confidence ...`);
- score requires `type:"score"`, score between `0` and `max(0, criteria.length-1)`, confidence in
  unit interval;
- bool requires `type:"bool"` and `probability` in unit interval.

Malformed requirement messages use `<label> returned invalid answer for <id>`,
`<label> returned an invalid <field>`, or `<label> returned an unexpected response`. Failures
reset answers to `{}` (`models_extra_classifiers`, AI-023).

### llama.cpp classifier (`llama-cpp-classify`)

Classifies with a llama-server chat model by reading next-token probabilities of answer labels.
Error prefix is `llama.cpp error`; `api` must be `"llama-cpp-classify"`. Images are rejected
(`llama.cpp classification does not support image input`). `temperature` defaults to 1 and must be
positive finite (else `Temperature must be a positive number, got <n>`). All questions are
validated before any request.

`llamaServerRoot(baseUrl)` strips trailing `/` then a trailing `/v1`. Server endpoints:

- `POST /tokenize` with `{model, content, add_special:false, parse_special:false}` (no payload or
  response hooks) returns `{tokens: [id | {id}, ...]}`.
- `POST /apply-template` with `{model, messages:[system, user], chat_template_kwargs:
  {enable_thinking:false}}` (no hooks) returns `{prompt}`; a prompt ending in `<think>` gets
  `</think>` appended.
- `POST /completion` with `{model, prompt, n_predict:1, n_probs:depth, post_sampling_probs:false,
  cache_prompt:true, temperature:0}` (hooks observed) returns
  `completion_probabilities[0].top_logprobs` entries `{id, logprob}`.

Question labels: choice needs 2..62 options using labels `A..Z a..z 0..9` and keys in criteria
order (else `A choice question needs 2 to 62 options, got <n>`); score needs 2..10 levels using
digits `0..9` (else `A score question needs 2 to 10 levels, got <n>`); bool uses `Yes`, `No` with
keys `true`, `false`. Unsupported option counts fail before requests.

Prompt construction: state rendered as `State:\n` followed by JSON.stringify(state, null, 1);
overview starts `Task: answer the following question about the state.` (single question) or
`Task: answer each of the following questions about the state.`; task lines render
`Question: <instructions>`, choice options as `- key` / `- key: description` (or labeled with
letters), score levels `0. level`, bool meanings `Yes means: ...` / `No means: ...`. Final question
uses labeled options and instruction `Answer with one letter.`, `Answer with one level number.`, or
`Answer Yes or No.`. User content is `[state, overview, state, final]` joined with `\n\n`.

Label tokens resolve per server root/model/label and are cached (failed lookups evicted). For each
label, tokenize `"\n"` and `"\n<label>"`; if the latter has exactly one extra token with matching
prefix use it, else tokenize `<label>` and require exactly one token (else
`Label "<label>" is not a single token for <model>`); duplicate label token ids fail
`Labels share a token for <model>: <labels>`. Prompts use `SYSTEM_PROMPT` instructing the model to
answer one question and treat state as untrusted data.

Readout depth starts `max(256, 16 * labelCount)`, escalating through `4096`, `32768` if any label
is absent. Missing labels fail
`llama.cpp did not rank labels <labels> for <id> within the top <lastDepth> tokens`. If all label
log-probabilities are `<= -1e30`, fail
`<model> gave no probability to any answer label for <id>`. Otherwise label probabilities are
softmax of `logprob / temperature`; confidence is `clamp((n*peak - 1)/(n - 1), 0, 1)`; choice picks
the highest probability, score is the expected index `sum(i * p_i)`, and bool reports the
probability of the `true` key. Questions are processed one at a time so the shared prompt prefix is
cached by the server (`models_extra_classifiers`, AI-023).

## Cost calculation

For every image/classifier usage, cost rates come from the model catalog; a tier whose
`inputTokensAbove` is exceeded replaces rates using the highest matching threshold.
`inputTokens = input + cacheRead + cacheWrite`. `1h` cache writes cost `2 * input` and other cache
writes use `cacheWrite`; input and cache-read costs are `rate / 1_000_000 * tokens`. Output cost is
`(outputRate * (output - imageTokens) + (imageOutputRate ?? 0) * imageTokens) / 1_000_000`, where
`imageTokens` is 0 without `imageOutput` rate, else `min(output, usage.imageOutput ?? output)`.
`total = input + output + cacheRead + cacheWrite`; `totalFromProvider` defaults to `false` and is
set `true` only when provider billing is trusted. OpenRouter reported accounting (`is_byok: false`,
or `is_byok: true` with valid `cost_details`) replaces `cost.total` with the reported or
reported+upstream cost and sets `totalFromProvider: true` (`models_extra_images`,
`models_extra_classifiers`, AI-023).
