# HTTP endpoint reference

| | |
|---|---|
| URL | `http://<listen address>:<port>/mcp`; on this PC always `http://127.0.0.1:39821/mcp` by default |
| Transport | MCP Streamable HTTP, JSON responses only (no server-sent events) |
| Method | `POST` |
| Authentication | `Authorization: Bearer <token>`, full-access or read-only |
| MCP protocol versions | `2025-06-18`, `2025-03-26`, `2024-11-05`; an unknown requested version gets `2025-06-18` |
| MCP methods | `initialize`, `ping`, `tools/list`, `tools/call`; notifications are accepted |

## Limits

- Request body: at most 256 KiB.
- Requests at once: 8, of which 2 only the full-access token can use.
- A client must send its whole request within 10 seconds; idle connections close after 30 seconds.
- One JSON-RPC message per request; batches are refused.

## Responses

Checks run in this order; the first that fails decides the response.

| Status | When |
|---|---|
| 404 | The path is not `/mcp`. |
| 403 | The request has an `Origin` header that isn't a loopback origin (such as `http://localhost:…`); browsers send one from web pages. Requests without `Origin` (non-browser clients) pass. |
| 401 | The token is missing or wrong. |
| 403 | The full-access token from another machine, while *Allow full access from other machines* is off. The body is a JSON-RPC error with code `-32001`. |
| 405 | The method isn't `POST` (with an `Allow: POST` header). |
| 413 | The body is larger than 256 KiB. |
| 503 | All request slots are busy. |
| 400 | The body isn't valid JSON (`-32700`), is a batch, or isn't a JSON-RPC request (`-32600`). |
| 202 | A notification was accepted (no body). |
| 200 | A JSON-RPC response. Tool errors are reported inside it, as JSON-RPC errors or tool results with `isError`. |
| 500 | An unexpected server error (empty body). |
