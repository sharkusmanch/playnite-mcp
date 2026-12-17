# Files and logs reference

The extension's data folder is:

```
%APPDATA%\Playnite\ExtensionsData\91541e68-421b-45d8-9e16-aa33d1ff269b\
```

## config.json

The [settings](settings.md). Tokens are stored encrypted with Windows DPAPI for the current user (`ProtectedToken`, `ProtectedReadOnlyToken`). Copied to another Windows account or PC, they can't be decrypted there, and new tokens are generated.

## changes.jsonl

The change journal: one JSON object per line, appended by every write and game control tool. Above 5 MB it is moved to `changes.1.jsonl` and a new file starts.

Every entry has:

| Field | Meaning |
|---|---|
| `time` | When, in UTC (ISO 8601). |
| `tool` | The tool that made the change. |
| `call` | Id shared by every entry from one call. |

and, depending on the tool:

| Fields | Written by |
|---|---|
| `id`, `name`, `before`, `after` | Tools that change games. For `update_game_metadata`, `before` has the tool's argument shape. |
| `created_<kind>` (`id`, `name`) | A value a call created, such as `created_tag`. |
| `removed`, `backup`, `excluded_from_import`, `exclusion_id` | `remove_games`. |
| `preset_id`, `name`, `before`, `after`, `deleted` | `save_filter_preset`, `delete_filter_presets`; `before` and `after` in `save_filter_preset`'s form. |
| `previous`, `previous_filter` | `apply_filter_preset`. |
| `event`, `scope`, `games_added`, `error` | `update_library`, when it starts and when it ends. |
| `method`, `app_id`, `library`, `command`, `event`, `install_directory` | `install_game`, `uninstall_game`: the request, then what Steam or Playnite reported. |
| `extension`, `menu`, `label`, `ids`, then `outcome` | `run_extension_action`: the item before it runs (`menu` starts with `main menu`, `game menu`, `global search`, `top panel` or `sidebar`), then a second entry with what it did (`returned`, `error`, `windows`, `notifications`). |
| `extension`, `integration`, `arguments`, then `result`, `result_omitted` or `result_invalid`, and `after_timeout` | A write tool from an [extension integration](extension-integrations.md#write-calls-change-limit-and-journal), once per successful call. |
| `id`, `type`, `text` | `dismiss_notifications`: each dismissed notification. |
| `renamed_<kind>`, `created_<kind>`, `deleted_<kind>` (`id`, `name` or `before`/`after`) | `rename_value`, `merge_values`, `delete_values`: each value renamed, created or deleted (`<kind>` is `tag`, `genre`, `company`, `age_rating`, ...). Games they change get `id`, `name`, `before`, `after` entries in `update_game_metadata`'s form. |
| `id`, `name`, `added` | `add_game`: the new game, with its install state, folder, platforms, source and play action. |

The hourly change limit is rebuilt from this file when Playnite starts.

## backups

`backups\<game id>\` holds copies made before Playnite deletes files:
- images replaced or removed by `set_game_image`;
- a removed game's stored record (`game.json`) and images, from `remove_games`.

The journal and the tool result name each copy. Backups are never deleted automatically.

## Logs

`%APPDATA%\Playnite\extensions.log`, lines starting with `PlayniteMcp`. `get_library_health` also reads this file to report failed library imports.
