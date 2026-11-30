#!/usr/bin/env python3
"""Call a running i1rr-unity-mcp Editor from a terminal using stateless HTTP."""

import argparse
import base64
import json
from pathlib import Path
import sys
from urllib import error, request
from uuid import uuid4


VERSION = "2026-07-28"
RESPONSE_LIMIT = 4 * 1024 * 1024


class NoRedirects(request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def project_root(start):
    root = start.resolve()
    for candidate in (root, *root.parents):
        if (candidate / "ProjectSettings" / "ProjectVersion.txt").is_file():
            return candidate
    raise ValueError("No Unity project here. Pass --project with the Unity project path.")


class EditorClient:
    def __init__(self, project, timeout):
        self.project = project
        self.timeout = timeout
        self.opener = request.build_opener(request.ProxyHandler({}), NoRedirects())
        library = project / "Library"
        try:
            port = int((library / "MCPServer.port").read_text(encoding="utf-8-sig").strip())
        except FileNotFoundError as exc:
            raise ValueError("No Editor endpoint found. Open the project and start i1rr-unity-mcp.") from exc
        if not 1 <= port <= 65535:
            raise ValueError("The Editor published an invalid MCP port.")
        self.endpoint = f"http://127.0.0.1:{port}/mcp"
        token = library / "MCPServer.token"
        self.token = token.read_text(encoding="utf-8-sig").strip() if token.is_file() else None

    def call(self, tool, arguments=None):
        request_id = str(uuid4())
        header_name = tool
        if any(not 32 < ord(char) < 127 for char in tool):
            header_name = "=?base64?" + base64.b64encode(tool.encode()).decode() + "?="
        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
            "MCP-Protocol-Version": VERSION,
            "Mcp-Method": "tools/call",
            "Mcp-Name": header_name,
        }
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        body = {
            "jsonrpc": "2.0", "id": request_id, "method": "tools/call",
            "params": {"name": tool, "arguments": arguments or {}, "_meta": {
                "io.modelcontextprotocol/protocolVersion": VERSION,
                "io.modelcontextprotocol/clientCapabilities": {},
                "io.modelcontextprotocol/clientInfo": {"name": "i1rr-unity-cli", "version": "1.0"},
            }},
        }
        req = request.Request(self.endpoint, json.dumps(body).encode(), headers)
        try:
            response = self.opener.open(req, timeout=self.timeout)
        except error.HTTPError as exc:
            response = exc
        with response:
            http_status = response.status
            if response.status == 401:
                raise ValueError("Unity rejected the local token. Check Dashboard authentication and the project endpoint.")
            if response.headers.get_content_type() == "text/event-stream":
                message = self.read_event_result(response, request_id)
            else:
                data = response.read(RESPONSE_LIMIT + 1)
                if len(data) > RESPONSE_LIMIT:
                    raise ValueError("MCP response exceeded the client size limit.")
                if response.status >= 400 and not data:
                    return {"error": response.reason, "http_status": response.status}, 1
                message = json.loads(data)
        if http_status >= 400 and "jsonrpc" not in message:
            return {**message, "http_status": http_status}, 1
        if message.get("id") != request_id and not (http_status >= 400 and message.get("id") is None and "error" in message):
            raise ValueError("MCP returned a response for a different request.")
        if "error" in message:
            return {"error": message["error"]}, 1
        result = message["result"]
        content = result.get("content", [])
        if len(content) == 1 and content[0].get("type") == "text":
            value = content[0]["text"]
            try:
                value = json.loads(value)
            except (TypeError, ValueError):
                pass
            if result.get("isError") and not isinstance(value, dict):
                value = {"error": value}
        else:
            value = result
        return value, int(bool(result.get("isError")))

    @staticmethod
    def read_event_result(response, request_id):
        data = []
        consumed = 0
        while line := response.readline(RESPONSE_LIMIT + 1):
            consumed += len(line)
            if consumed > RESPONSE_LIMIT:
                raise ValueError("MCP stream exceeded the client size limit.")
            if line.startswith(b"data:"):
                data.append(line[5:].strip())
            elif not line.strip() and data:
                message = json.loads(b"\n".join(data))
                if message.get("id") == request_id and ("result" in message or "error" in message):
                    return message
                data.clear()
        raise ValueError("Unity closed the stream before returning a result.")

    def check_project(self):
        state, code = self.call("get_editor_state")
        if code or not isinstance(state, dict) or not state.get("projectPath"):
            raise ValueError(f"The Editor could not identify this project: {state}")
        if Path(state["projectPath"]).resolve() != self.project:
            raise ValueError("The published endpoint answered for a different project. Recheck the Dashboard port.")
        return state


def main():
    parser = argparse.ArgumentParser(prog="i1rr-unity", description=__doc__)
    parser.add_argument("--project", type=Path, default=Path.cwd(), help="Unity project directory")
    parser.add_argument("--timeout", type=float, default=40, help="Seconds to wait for each request")
    subcommands = parser.add_subparsers(dest="command", required=True)
    subcommands.add_parser("status", help="Verify Editor identity and print JSON state")
    start = subcommands.add_parser("run-tests", help="Start named tests and return a run ID")
    start.add_argument("test", nargs="+")
    start.add_argument("--mode", choices=("EditMode", "PlayMode"), default="EditMode")
    start.add_argument("--run-id", help="Reuse this UUID to check a submission after interruption")
    start.add_argument("--marker", help="Link a Game View clip to this exact PlayMode log marker")
    start.add_argument("--frames", type=int)
    start.add_argument("--fps", type=int)
    subcommands.add_parser("test-status", help="Read a test and its capture result").add_argument("run_id")
    subcommands.add_parser("capture-status", help="Find a standalone Game View clip").add_argument("capture_id")
    call = subcommands.add_parser("call", help="Call an MCP tool with JSON arguments")
    call.add_argument("tool")
    call.add_argument("--arguments", default="{}")
    args = parser.parse_args()
    if not 0 < args.timeout <= 600:
        parser.error("--timeout must be greater than 0 and at most 600 seconds")
    try:
        client = EditorClient(project_root(args.project), args.timeout)
        state = client.check_project()
        code = 0
        if args.command == "status":
            value = state
        elif args.command == "run-tests":
            run_id = args.run_id or str(uuid4())
            parameters = {"run_id": run_id, "mode": args.mode, "tests": args.test}
            if args.marker is not None:
                parameters["capture"] = {"marker": args.marker, **{
                    name: getattr(args, name) for name in ("frames", "fps") if getattr(args, name) is not None
                }}
            elif args.frames is not None or args.fps is not None:
                parser.error("--frames and --fps require --marker")
            print(f"Run ID {run_id}", file=sys.stderr, flush=True)
            value, code = client.call("run_tests", parameters)
            if isinstance(value, dict) and value.get("status") == "not_started":
                code = 1
        elif args.command == "test-status":
            value, code = client.call("get_test_run", {"run_id": args.run_id})
        elif args.command == "capture-status":
            value, code = client.call("get_game_view_sequence", {"capture_id": args.capture_id})
        else:
            parameters = json.loads(args.arguments)
            if not isinstance(parameters, dict):
                parser.error("--arguments must be a JSON object")
            value, code = client.call(args.tool, parameters)
        print(json.dumps(value, ensure_ascii=False))
        return code
    except (OSError, KeyError, TypeError, ValueError) as exc:
        print(json.dumps({"error": str(exc)}, ensure_ascii=False), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
