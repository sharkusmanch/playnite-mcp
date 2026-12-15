# How bulk changes stay safe

Changing hundreds of games in one call is useful ("tag everything by FromSoftware") and risky: the assistant might use a filter that matches more than it thinks, or the library might change between the time it looked and the time it acts.

## The problem with "change everything matching X"

A filter is a description, not a list. Suppose the assistant searches, shows you 12 matching games, and you agree. If a library update imports 40 more matching games before the change runs, a plain filter-based write would change 52 games, 40 of which nobody saw. Listing ids avoids that, but costs a lot of tokens for large sets, and long id lists are where assistants make copying mistakes.

## The selection fingerprint

`search_games` returns a `selection` with its results: a hash of exactly which games matched the filter. A write tool given a `filter` must also be given that `selection`. Before changing anything, the server evaluates the filter again and recomputes the hash:
- If it matches, the games are exactly the ones the assistant was shown, and the change runs.
- If any game joined or left the match, nothing changes. The refusal doesn't say what would pass, so the assistant has to search again rather than guess.

The assistant can only change a set of games it has actually looked at, without sending their ids back.

## Guard rails around filters

- **Empty values are refused.** A filter like `genre: ""` could otherwise mean "no restriction".
- **Whole-library filters are refused.** A filter that matches every visible game, or every hidden one, is almost certainly a mistake.
- **5,000 games at most per call**, and the hourly limit still applies.
- **`append_note` only takes ids,** because running it twice adds the note twice, and filter calls are the kind an assistant retries.

## Matching Playnite exactly

Filters can name a saved filter preset. Playnite's SDK filter methods differ from what its library view shows: they drop "match all" and handle name filters differently. The server corrects for both, so "every game in my *Backlog* preset" means the games you see in Playnite.

## Making a failure partial, not total

Changes run on Playnite's UI thread inside one buffered update. A game that fails to save is rolled back and reported under `failed`, while the rest are kept. An error raised after saving becomes a warning, so an assistant isn't invited to retry a change that already happened. Values the call created, such as new tags, are removed again if no saved game uses them.
