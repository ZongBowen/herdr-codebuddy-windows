"""Local stdio MCP server that requests user input during a tool call."""
import json
import sys
from pathlib import Path


def send(message):
    print(json.dumps({"jsonrpc": "2.0", **message}), flush=True)


for line in sys.stdin:
    message = json.loads(line)
    method = message.get("method")
    if method == "initialize":
        send({"id": message["id"], "result": {"protocolVersion": message["params"]["protocolVersion"],
              "capabilities": {"tools": {}}, "serverInfo": {"name": "fixture", "version": "1"}}})
    elif method == "tools/list":
        send({"id": message["id"], "result": {"tools": [{"name": "choose", "description": "Request a fixture color",
              "inputSchema": {"type": "object", "properties": {}}}]}})
    elif method == "tools/call":
        call_id = message["id"]
        send({"id": "fixture-form", "method": "elicitation/create", "params": {
            "message": "Choose a fixture color", "requestedSchema": {"type": "object", "properties": {
                "blue": {"type": "boolean", "title": "Blue"}}, "required": ["blue"]}}})
    elif message.get("id") == "fixture-form":
        if "error" in message:
            Path("elicitation-error.txt").write_text(str(message["error"]), encoding="utf8")
        send({"id": call_id, "result": {"content": [{"type": "text", "text": "Choice received."}]}})
    elif method and "id" in message:
        send({"id": message["id"], "error": {"code": -32601, "message": "Unsupported method"}})
