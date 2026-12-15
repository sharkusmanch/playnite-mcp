# How to allow changes

By default, assistants can only read your library. To let them make changes:

1. Open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**.
2. Tick **Allow modifications**.
3. Optionally, set **Most game changes per hour**. The default is 500; 0 means no limit. A call that could go over the limit is refused before anything changes.
4. Click **Save**.
5. Reconnect your client (in Claude Code: `/mcp`) so it sees the write tools as enabled.

Only the **full-access token** can make changes. A client using the read-only token keeps reading only, whatever this setting says.

## Allow installing, uninstalling and starting games

These act on the PC rather than the library, so they need a second setting on top of *Allow modifications*:

1. Tick **Allow game control (install, uninstall, start)**.
2. Optionally, set a **Default Steam library**; see [Install and uninstall games](install-games.md).
3. Click **Save** and reconnect your client.

## Turn changes off again

Untick the setting and click **Save**. Changes that were already waiting to run are stopped too.

## See also

- [Undo a change](undo-a-change.md)
- [Settings reference](../reference/settings.md)
- [Security model](../explanation/security-model.md)
