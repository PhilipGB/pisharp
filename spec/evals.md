# Behavioral evaluations (`pi-evals`)

Matrix: `EVALS-001` (**Open** — implementation and conformance fixtures pending; no scope
reduction is approved).

`pi-evals` is the behavioral evaluation runner and documentation-lift harness for Pi's coding
agent. It is built around Vitest-style eval suites with a deterministic task plan/report layer.

## File conventions and suites

- Eval definitions live flat under `evals/`:
  - `*.docs.eval.ts` are documentation-lift evaluations. `eval:docs` runs each case in isolated
    `without_docs` and `with_docs` containers and reports lift.
  - Other `*.eval.ts` files are host evaluations: `eval:host` runs the smoke suite; `eval:audit`
    runs the documentation audit. These are ordinary evaluation suites, not paired comparisons.
- Eval suites and fixtures live under `evals/`; container/image build files under `docker/`.
- Host smoke, documentation audit, and documentation-lift evaluations require `PI_PROVIDER` and
  `PI_MODEL`; `npm run eval -w packages/evals` runs host smoke then docs comparison, while
  `eval:audit` is explicit because it scans every documentation page.
- The codemode tool-loadout evaluation compares: codemode with `api()` versus
  `tool_search`, and a third variant with paging/slug contract text in parameter descriptions.
  It reports correctness and session usage/cost per loadout; the task uses eleven namespaces of
  distracting tools and needs the paging/slug/cent contract to succeed.

## Runner contracts

- The plan expands cases into `(case, variant, repetition)` tasks.
- The Docker runner builds two images (with/without docs), discovers cases, and runs one isolated
  arm in a container with throwaway data; no real user home/config or credentials.
- The CLI orchestrates a comparison, parsing flags after `--` to docs eval.
- The harness adapts evaluation suites to the runner's provider/model/container interface.
- The report reader parses Vitest JSON reports, pairs arms, and computes lift statistics
  (pass-rate difference, confidence/aggregate summary as defined by the report schema).
- Results are deterministic given fixed provider/model responses/fixtures; failures include the
  failing case/variant/repetition identifiers and diff details. Container cleanup runs on
  success/failure/cancel and never leaves containers running.
