# Cold-read audit record format

The final audit is performed by an independent reviewer whose only inputs are `spec/` and
`conformance/` (no source code, no `reference/pi` checkout). Record the result in
`docs/audits/cold-read.json`; `./verify --final` checks it with `scripts/check-audit.py`.

Required JSON shape:

```json
{
  "status": "resolved",
  "auditor": "independent-reviewer-identity",
  "independent": true,
  "date": "YYYY-MM-DD",
  "referenceCommit": "c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e",
  "scope": ["spec/", "conformance/"],
  "inputs": ["spec/", "conformance/"],
  "findings": [
    {
      "id": "F-1",
      "description": "Gap found from spec + conformance alone",
      "resolved": true,
      "resolution": "What was corrected and where",
      "evidence": [
        {
          "path": "spec/example.md",
          "sha256": "optional 64-hex sha256 of file bytes",
          "contains": "optional required substring",
          "line": 1,
          "test": "optional conformance/tests/test_*.py or tests/... test file",
          "matrixRow": "optional Verified matrix row id"
        }
      ]
    }
  ]
}
```

Every finding must be `resolved: true` with non-empty resolution evidence; evidence paths must
exist inside this repository, be non-empty, and pass their optional sha256/contains/line/test/
matrixRow checks. Missing files, unresolved findings, non-independent or scope-expanded inputs
fail verification.
