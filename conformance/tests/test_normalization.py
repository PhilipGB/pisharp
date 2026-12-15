"""Regression tests for conformance normalisation.

Every transformation must be limited to genuinely nondeterministic runtime data;
changing any deterministic value must still produce a detectable diff.
"""
import base64
import unittest
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import harness


class NormalizationRegressionTests(unittest.TestCase):
    def test_deterministic_values_are_not_rewritten(self):
        base = {
            "text": "hello",
            "status": 200,
            "note": "2024-12-03T14:00:00.000Z",  # ISO text outside a clock field
            "durationMs": "fixed-duration",       # non-numeric duration is deterministic data
            "stack": "deterministic stack data",   # arbitrary stack field preserved
            "id": "abcdef12",                      # id outside session-entry shape preserved
            "nested": {"id": "abcdef12"},
            "header": {"x-custom": "one"},
        }
        changed = {
            "text": "hello!",
            "status": 201,
            "note": "2024-12-03T14:00:00.001Z",
            "durationMs": "different-duration",
            "stack": "different deterministic stack data",
            "id": "abcdef13",
            "nested": {"id": "abcdef13"},
            "header": {"x-custom": "two"},
        }
        norm_base = harness.normalize_value(base, None)
        norm_changed = harness.normalize_value(changed, None)
        self.assertNotEqual(norm_base, norm_changed)
        for key in base:
            self.assertNotEqual(norm_base[key], norm_changed[key], f"deterministic difference hidden for {key}")

    def test_nondeterministic_clock_fields_normalize(self):
        a = {"timestamp": 1733234401000, "timestampMs": 1733234401000, "labelTimestamp": "2024-12-03T14:00:00.000Z", "durationMs": 12}
        b = {"timestamp": 1733234402000, "timestampMs": 1733234402000, "labelTimestamp": "2024-12-04T15:01:01.000Z", "durationMs": 98}
        self.assertEqual(harness.normalize_value(a, None), harness.normalize_value(b, None))
        self.assertEqual(harness.normalize_value({"timestamp": "fixed"}, None), {"timestamp": "fixed"})

    def test_runtime_stack_trace_normalized_but_deterministic_stack_kept(self):
        stack = "PiMessagesResponseError: bad\n    at createError (file:///oracle/x.js:1:2)\n    at process (node:internal/process:3:4)"
        self.assertEqual(harness.normalize_value({"error": {"stack": stack, "name": "Err"}}, None), {"error": {"name": "Err"}})
        self.assertEqual(
            harness.normalize_value({"stack": "trace one"}, None),
            {"stack": "trace one"},
        )
        self.assertNotEqual(
            harness.normalize_value({"stack": "trace one"}, None),
            harness.normalize_value({"stack": "trace two"}, None),
        )

    def test_session_ids_only_normalized_when_generated_uuid(self):
        uid = "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d01"
        uid2 = "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d02"
        self.assertEqual(
            harness.normalize_value({"sessionId": uid, "prompt_cache_key": uid, "pi-memory-scope": uid}, None),
            {"sessionId": "<SESSION_ID>", "prompt_cache_key": "<SESSION_ID>", "pi-memory-scope": "<SESSION_ID>"},
        )
        self.assertEqual(harness.normalize_value({"sessionId": "fixed-session"}, None), {"sessionId": "fixed-session"})
        self.assertNotEqual(
            harness.normalize_value({"sessionId": "sess-1"}, None),
            harness.normalize_value({"sessionId": "sess-2"}, None),
        )
        # Generic fields with UUID-like text are deterministic unless they are a known session-id field.
        self.assertNotEqual(
            harness.normalize_value({"body": uid}, None),
            harness.normalize_value({"body": uid2}, None),
        )
        self.assertNotEqual(
            harness.normalize_value({"sessionId": uid}, None),
            harness.normalize_value({"sessionId": uid2}, None) | {"sessionId": "different"},
        )

    def test_session_entry_id_mapping_detects_structural_difference(self):
        e1 = {"type": "message", "id": "aaaaaaaa", "parentId": None, "timestamp": "2024-12-03T14:00:00.000Z"}
        e2 = {"type": "message", "id": "bbbbbbbb", "parentId": "aaaaaaaa", "timestamp": "2024-12-03T14:00:00.000Z"}
        same = harness.normalize_records([e1, e2], None)
        different = harness.normalize_records(
            [e1, {**e2, "parentId": "cccccccc"}], None
        )
        self.assertEqual(same[0]["id"], "<ID1>")
        self.assertEqual(same[1]["parentId"], "<ID1>")
        self.assertNotEqual(same, different)

    def test_tool_execution_update_chunk_boundaries_normalize_but_content_differences_detect(self):
        def rec(kind, **extra):
            base = {"type": kind, "toolCallId": "call_1", "toolName": "bash", "args": {"command": "seq 1 5"}}
            base.update(extra)
            return base

        empty = rec("tool_execution_update", partialResult={"content": []})
        mid = rec("tool_execution_update", partialResult={"content": [{"type": "text", "text": "1\n2"}]})
        last = rec("tool_execution_update", partialResult={"content": [{"type": "text", "text": "1\n2\n3\n4\n5"}]})
        end = rec("tool_execution_end", result={"content": [{"type": "text", "text": "1\n2\n3\n4\n5"}], "details": {}}, isError=False)
        with_mid = harness.normalize_records([rec("tool_execution_start"), empty, mid, last, end], None)
        without_mid = harness.normalize_records([rec("tool_execution_start"), empty, last, end], None)
        self.assertEqual(with_mid, without_mid)
        self.assertEqual(len([r for r in with_mid if r.get("type") == "tool_execution_update"]), 2)
        # Missing final partial update or changed first/final partial content is detected.
        only_empty = harness.normalize_records([empty, end], None)
        self.assertNotEqual(with_mid, only_empty)
        changed_last = harness.normalize_records(
            [remake for remake in (rec("tool_execution_start"), empty, mid,
             rec("tool_execution_update", partialResult={"content": [{"type": "text", "text": "different"}]}), end)],
            None,
        )
        self.assertNotEqual(with_mid, changed_last)
        changed_final = harness.normalize_records(
            [rec("tool_execution_start"), empty, last,
             rec("tool_execution_end", result={"content": [{"type": "text", "text": "different"}], "details": {}}, isError=False)],
            None,
        )
        self.assertNotEqual(with_mid, changed_final)

    def test_fixed_session_header_ids_are_detected(self):
        a = [{"type": "session", "version": 3, "id": "sess-1", "timestamp": "2024-12-03T14:00:00.000Z"}]
        b = [{"type": "session", "version": 3, "id": "sess-2", "timestamp": "2024-12-03T14:00:00.000Z"}]
        self.assertNotEqual(harness.normalize_records(a, None), harness.normalize_records(b, None))
        gen_a = [{"type": "session", "version": 3, "id": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d01", "timestamp": "2024-12-03T14:00:00.000Z"}]
        gen_b = [{"type": "session", "version": 3, "id": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d02", "timestamp": "2024-12-03T14:00:00.000Z"}]
        self.assertEqual(harness.normalize_records(gen_a, None), harness.normalize_records(gen_b, None))

    def test_request_header_normalization_is_narrow(self):
        def req(headers):
            return {"method": "POST", "path": "/v1/chat/completions", "headers": headers, "body": None}

        base = {
            "host": "127.0.0.1:40001",
            "content-length": "42",
            "content-type": "application/json",
            "authorization": "Bearer sk-test",
            "user-agent": "pi/1.10.0 (linux; node/v24.0.0; x64)",
            "x-goog-api-client": "google-genai-sdk/3.6.1 gl-node/v24.0.0",
            "accept-language": "*",
            "connection": "keep-alive",
            "x-custom": "one",
            "session-id": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d01",
        }
        other = {
            **base,
            "host": "127.0.0.1:49999",
            "user-agent": "pi/1.10.0 (linux; dotnet/10.0.0; x64)",
            "x-goog-api-client": "google-genai-sdk/3.6.1 gl-dotnet/10.0.0",
            "accept-language": "en",
            "connection": "close",
            "session-id": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d02",
        }
        self.assertEqual(
            harness.normalize_request(req(base), "p", "a", "t"),
            harness.normalize_request(req(other), "p", "a", "t"),
        )
        for key, bad_value in [
            ("content-length", "43"),
            ("content-type", "application/json; charset=utf-8"),
            ("x-custom", "two"),
            ("authorization", "Bearer sk-other"),
            ("host", "example.test:40001"),
            ("user-agent", "pi/1.11.0 (linux; node/v24; x64)"),
            ("x-goog-api-client", "google-genai-sdk/3.7.0 gl-node/v24"),
        ]:
            changed = {**base, key: bad_value}
            self.assertNotEqual(
                harness.normalize_request(req(base), "p", "a", "t"),
                harness.normalize_request(req(changed), "p", "a", "t"),
                f"deterministic header difference hidden: {key}",
            )

    def test_content_length_tracks_path_normalized_body_and_detects_mismatch(self):
        def req(raw: bytes, body: dict, declared: str | None = None):
            headers = {"content-length": declared if declared is not None else str(len(raw))}
            return {"method": "POST", "path": "/v1/chat/completions", "headers": headers,
                    "body": body, "_raw_body": raw}

        tmp, proj, agent = "/tmp/pi-aaa", "/tmp/pi-aaa/proj", "/tmp/pi-aaa/agent"
        raw_a = b'{"cwd":"/tmp/pi-aaa/proj","n":"one"}'
        raw_b = b'{"cwd":"/tmp/pi-aaa/proj","n":"three"}'
        body_a = {"cwd": "/tmp/pi-aaa/proj", "n": "one"}
        body_b = {"cwd": "/tmp/pi-aaa/proj", "n": "three"}
        norm_a = harness.normalize_request(req(raw_a, body_a), proj, agent, tmp)
        norm_b = harness.normalize_request(req(raw_b, body_b), proj, agent, tmp)
        self.assertNotEqual(norm_a["headers"]["content-length"], norm_b["headers"]["content-length"])
        # Same normalized path yields same length even when temp roots have different raw lengths.
        other_tmp, other_proj, other_agent = "/tmp/x", "/tmp/x/proj", "/tmp/x/agent"
        raw_other = b'{"cwd":"/tmp/x/proj","n":"one"}'
        body_other = {"cwd": "/tmp/x/proj", "n": "one"}
        norm_other = harness.normalize_request(req(raw_other, body_other), other_proj, other_agent, other_tmp)
        self.assertEqual(norm_a["headers"]["content-length"], norm_other["headers"]["content-length"])
        # A lying content-length header is not silently repaired.
        bad = harness.normalize_request(req(raw_a, body_a, "999"), proj, agent, tmp)
        self.assertIn("INVALID", bad["headers"]["content-length"])

    def test_paths_ports_and_bash_logs_normalize_only_matching_values(self):
        tmp, proj, agent = "/tmp/pi-x", "/tmp/pi-x/proj", "/tmp/pi-x/agent"
        raw = {
            "path": "/tmp/pi-x/proj/file.txt",
            "agent": "/tmp/pi-x/agent/auth.json",
            "url": "http://127.0.0.1:43123/v1/messages",
            "log": "/tmp/pi-bash-0123456789abcdef.log",
            "other": "/tmp/isolated/other",
        }
        norm = harness.replace_paths(harness.normalize_value(raw, None), tmp, proj, agent)
        self.assertEqual(norm["path"], "<PROJ>/file.txt")
        self.assertEqual(norm["agent"], "<AGENT>/auth.json")
        self.assertEqual(norm["url"], "http://127.0.0.1:<PORT>/v1/messages")
        self.assertEqual(norm["log"], "/tmp/pi-bash-<RANDOM>.log")
        self.assertEqual(norm["other"], "/tmp/isolated/other")
        changed = {**raw, "other": "/tmp/isolated/different"}
        self.assertNotEqual(
            harness.replace_paths(harness.normalize_value(raw, None), tmp, proj, agent),
            harness.replace_paths(harness.normalize_value(changed, None), tmp, proj, agent),
        )

    def test_file_content_normalization_only_rewrites_paths_inside_session_payload(self):
        raw = {"cwd": "/tmp/pi-x/proj", "note": "same"}
        encoded = base64.b64encode(__import__("json").dumps(raw).encode()).decode()
        html = f'<script id="session-data" type="application/json">{encoded}</script><div>body</div>'
        norm = harness.normalize_file_content("out.html", html, "/tmp/pi-x", "/tmp/pi-x/proj", "/tmp/pi-x/agent")
        self.assertNotEqual(norm, html)
        self.assertIn(base64.b64encode(b'{"cwd": "<PROJ>", "note": "same"}').decode(), norm)
        changed = html.replace("body", "different")
        self.assertNotEqual(
            norm,
            harness.normalize_file_content("out.html", changed, "/tmp/pi-x", "/tmp/pi-x/proj", "/tmp/pi-x/agent"),
        )

    def test_probe_normalizers_are_narrow(self):
        faux = {"api": "faux:1733234401000:abc123", "id": "deferred:1733234401000:abc123", "text": "hello"}
        faux_other = {"api": "faux:1733234409000:zzz999", "id": "deferred:1733234409000:zzz999", "text": "hello"}
        self.assertEqual(harness.normalize_faux_probe(faux), harness.normalize_faux_probe(faux_other))
        self.assertNotEqual(
            harness.normalize_faux_probe(faux),
            harness.normalize_faux_probe({**faux, "text": "different"}),
        )
        self.assertNotEqual(
            harness.normalize_faux_probe({"id": "deferred:fixed"}),
            harness.normalize_faux_probe({"id": "deferred:other"}),
        )
        tele_a = {
            "name": "root",
            "startedMs": 1700000000000,
            "endedMs": 1700000000123,
            "traceId": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d01",
            "badTime": "fixed-time",
        }
        tele_b = {
            "name": "root",
            "startedMs": 1700000009999,
            "endedMs": 1700000010000,
            "traceId": "0190ac1e-7c43-7b6e-9a55-7c6ea1f44d02",
            "badTime": "fixed-time",
        }
        self.assertEqual(harness.normalize_telemetry_probe(tele_a), harness.normalize_telemetry_probe(tele_b))
        self.assertNotEqual(
            harness.normalize_telemetry_probe(tele_a),
            harness.normalize_telemetry_probe({**tele_a, "name": "child"}),
        )
        self.assertNotEqual(
            harness.normalize_telemetry_probe(tele_a),
            harness.normalize_telemetry_probe({**tele_a, "badTime": "other-time"}),
        )


if __name__ == "__main__":
    unittest.main()
