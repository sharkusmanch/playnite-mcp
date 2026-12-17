# How to connect a client

Every client needs the server's URL and a token. Both are in the settings: open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**, **Connect a client** tab. It shows ready-to-copy configuration for each client below, with your port and full-access token filled in.

Give a client that only needs to read the **read-only token** instead; see the [security model](../explanation/security-model.md).

## Claude Code

Copy the command from the **Connect a client** tab and run it:

```sh
claude mcp add --transport http --scope user playnite http://127.0.0.1:39821/mcp --header "Authorization: Bearer YOUR_TOKEN"
```

`--scope user` makes the server available in all your projects. Check the connection with `claude mcp get playnite`.

## Claude Desktop

Claude Desktop starts local servers as processes, so it connects through the [`mcp-remote`](https://www.npmjs.com/package/mcp-remote) bridge, which needs [Node.js](https://nodejs.org) 18 or newer.

1. Open **Settings > Developer > Edit Config**.
2. Add the snippet from the **Connect a client** tab to `claude_desktop_config.json`:

   ```json
   {
     "mcpServers": {
       "playnite": {
         "command": "npx",
         "args": ["-y", "mcp-remote", "http://127.0.0.1:39821/mcp", "--header", "Authorization:${AUTH_HEADER}"],
         "env": { "AUTH_HEADER": "Bearer YOUR_TOKEN" }
       }
     }
   }
   ```

   Keep `Authorization:${AUTH_HEADER}` exactly as written: `mcp-remote` fills in the variable itself, and leaving out the space avoids argument quoting problems on Windows.
3. Restart Claude Desktop.

## LM Studio, Cursor and other `mcp.json` clients

Add this to the client's `mcp.json` (in LM Studio: **Program > Install > Edit mcp.json**):

```json
{
  "mcpServers": {
    "playnite": {
      "url": "http://127.0.0.1:39821/mcp",
      "headers": { "Authorization": "Bearer YOUR_TOKEN" }
    }
  }
}
```

## Open WebUI

Add an MCP server of type *Streamable HTTP* with the URL `http://127.0.0.1:39821/mcp` and bearer authentication with your token.

This only works if Open WebUI runs directly on the same Windows machine. A Docker container can't reach `127.0.0.1` of the host: add an address it can reach, as described in [Reach the server from other machines](reach-from-other-machines.md).

## A client on another machine

Use the URL with that machine's view of this PC, for example `http://100.64.0.1:39821/mcp` for a Tailscale address, after you [open the server to that network](reach-from-other-machines.md). Use the read-only token unless you have allowed full access from other machines.

## After changing settings

Clients cache the tool list. After you turn *Allow modifications* or *Allow game control* on or off, reconnect the client (in Claude Code: `/mcp`) or restart it.
