# Settings page in tabs

## Intent

The Playnite MCP Server settings page is one long column without headings. Switches that depend on "Allow modifications" look like its equals, the help text is a long paragraph per switch, and client setup sits at the very bottom. Split it into settings categories so each setting is easy to find and the dependencies are visible.

- **Goals:** categories with short pages; visible dependencies; shorter help text.
- **Non-goals:** new settings, changed defaults, changed behaviour, changed storage.
- **Anti-goals:** custom colours or styles that fight Playnite themes; hiding a security warning where it matters.

## Approaches

- **A. Tabs (chosen):** one tab per category, like many extensions' settings. Pages are short and setup gets its own tab. Not everything is visible at once.
- B. One page with headed groups: everything visible, but just as long.
- C. Collapsible sections: compact, but forgets what was open, and can hide warnings.

## Design

A `TabControl` with Playnite's default styling. Each tab scrolls on its own.

1. **Server:** Enable MCP server, status, port.
2. **Access:**
   - Full-access and read-only tokens with Copy and Regenerate.
   - Listen addresses.
   - When another address is listed, the remote panel: the URLs other machines use, the plain-HTTP warning, "Allow full access from other machines", and the URL reservation and firewall commands.
3. **Permissions:**
   - "Allow modifications" first.
   - Under it, indented: *Most game changes per hour*, then "Allow game control" (with *Default Steam library* indented under that), "Allow extension actions" and "Allow extension integrations".
   - The dependent controls are greyed out while "Allow modifications" is off, and keep their values.
   - The default Steam library is greyed out while game control is off.
4. **Connect a client:** the Claude Code command, the Claude Desktop config and the mcp.json snippet, each with Copy. A line says the snippets use the full-access token from *Access*.

**Text:** each switch gets one or two plain sentences of help. Longer detail moves to a tooltip on the switch.

**Tests:** the existing test that loads the view stays. A new test loads the view with its view model on the UI thread and checks that every binding in every tab resolves, so a mistyped property name fails CI instead of silently showing nothing.

**Docs:** `docs/reference/settings.md` gains the tab each setting is on. Other pages that name the settings path ("Add-ons > Extensions settings > Generic > Playnite MCP Server") gain the tab where they name a setting.

## Left to the builder

- Exact wording of the shortened help text and tooltips.
- Whether *Access* shows the read-only explanation as a line or a tooltip.
