# How to undo a change

There is no single undo button. Every change is in the [journal](../reference/files.md#changesjsonl), `changes.jsonl`, with what was there before, and most changes can be reversed with the matching tool. The easiest way is to ask the assistant:

> Undo the changes you made to my tags today; the journal is at `%APPDATA%\Playnite\ExtensionsData\91541e68-421b-45d8-9e16-aa33d1ff269b\changes.jsonl`.

If the assistant can't read files on that PC, open the journal yourself and find the entries by time and `tool`. Entries from one call share a `call` id.

| Change | How to reverse it |
|---|---|
| `add_tags` / `remove_tags` | The opposite tool with the same tags. A tag the call created stays defined (the journal names it under `created_tag`), and you can delete it in Playnite. |
| `set_completion_status`, `set_favorite`, `set_hidden`, `set_user_score` | The same tool with the `before` value. |
| `update_game_metadata` | Pass the entry's `before` back to `update_game_metadata` as the arguments; it has the same shape. |
| `append_note` | Edit the game's notes in Playnite. |
| `set_game_image` | Pass the backup path the journal names to `set_game_image`. Replaced images are copied to `backups\<game id>\` first. |
| `remove_games` | Re-add the game by hand. Its stored record is in `backups\<game id>\game.json` and its images next to it. If the removal added an import exclusion, remove that exclusion too. |
| `save_filter_preset` | Pass the entry's `before` back to `save_filter_preset`. |
| `delete_filter_presets` | Pass the entry's `before` to `save_filter_preset`; it re-creates the preset with its id. |
| `add_import_exclusions` / `remove_import_exclusions` | The opposite tool. Removed exclusions are journaled in `add_import_exclusions`' form. |
| `update_library` | The games it added are listed in its journal entry; `remove_games` removes them. |
| `install_game` / `uninstall_game` | Install or uninstall again. An uninstall deleted the game's files, which can't be restored. |
| `apply_filter_preset`, `select_games` | Only the view changed. `apply_filter_preset`'s entry records the filter that was active before. |

## See also

- [Files and logs](../reference/files.md): the journal and backups
- [Tools reference](../reference/tools.md)
