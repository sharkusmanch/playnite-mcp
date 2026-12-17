# How to replace a leaked token

1. Open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**, **Access** tab.
2. Click **Regenerate** next to the token that leaked: the full-access token or the read-only token.
3. Click **Save**. The old token stops working immediately.
4. Update every client that used it, with the new token or the refreshed configuration from the **Connect a client** tab. For Claude Code:

   ```sh
   claude mcp remove playnite --scope user
   claude mcp add --transport http --scope user playnite http://127.0.0.1:39821/mcp --header "Authorization: Bearer NEW_TOKEN"
   ```

If you once used the original extension (`PlayniteMcp_147fd9df-...`), its plain-text token is still in `%APPDATA%\Playnite\ExtensionsData\147fd9df-a4bd-498d-a4cd-78a4d2c4cc31\config.json`. This extension never reads it; delete that folder once the original is uninstalled.
