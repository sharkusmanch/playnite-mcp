# How to change many games at once

Needs [*Allow modifications*](allow-changes.md) and the full-access token.

Ask the assistant in plain words, for example:

> Tag everything by FromSoftware as "Soulslike".

Behind the scenes, a well-behaved assistant does this:

1. **Search first.** It runs `search_games` with filters (here, `developer: FromSoftware`) and looks at the results. The response includes a `selection`: a fingerprint of exactly which games matched.
2. **Change by filter.** It calls the write tool (`add_tags`) with the same filters as `filter` and that `selection`, instead of listing ids.
3. **The server re-checks.** If any game has joined or left the match since the search, nothing changes and the call is refused. The assistant then searches again and shows you the new result.

You can help it get this right:
- **Ask to see the list first** for a large or unusual change: "Show me which games match before you change anything."
- **Use exact names.** Ask it to check `list_values` for the genre, tag or developer spelling your library uses.
- **Use a filter preset.** If you already have a preset in Playnite for these games, name it: "Tag every game in my *Backlog* preset…". Filters accept `preset`, and match exactly what Playnite shows for that preset.

## Give each game its own value

To set a different value per game (for example a corrected release date for each of 30 games), `update_game_metadata` takes `updates`: a list of up to 200 entries like `{ "id": "…", "release_date": "…" }`, all in one call.

## Limits

- Up to 200 game ids per call (`set_game_image` takes one, `remove_games` ten), or up to 5,000 games by filter.
- `append_note` only takes ids, because repeating it would add the note twice.
- Filters with empty values, or that match every visible (or every hidden) game, are refused.
- The hourly change limit still applies; a call that would go over it is refused before anything changes.

## Afterwards

The result lists which games were updated, unchanged, failed to save or not found. Lists longer than 20 are cut to 10 plus a count; the [journal](../reference/files.md#changesjsonl) has every game, and all entries from one call share a `call` id. To show you the result in Playnite, the assistant can call `select_games`.

See [How bulk changes stay safe](../explanation/safe-bulk-changes.md) for why it works this way.
