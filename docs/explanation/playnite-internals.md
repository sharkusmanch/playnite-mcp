# Using Playnite's internals

Almost everything goes through PlayniteSDK, the public API for extensions. One tool can't: `update_library`.

## Why reflection

The SDK has no call to run a library update, the same as *Menu > Update game library*. Reimplementing it would mean calling each library add-on and merging results the way Playnite does, and getting it subtly wrong. Instead, the tool calls Playnite's own `MainViewModelBase.UpdateLibrary` through reflection. You get exactly what the menu does: the progress bar, metadata download for new games, and the events other add-ons listen for.

## Keeping it from breaking silently

Internal members can change in any Playnite release. Three things keep that from hurting:
1. **A declared contract.** Every member the tool relies on (types, names, parameter and return types) is listed in `LibraryUpdater.Contract` in `src/PlayniteMcp/Tools/LibraryUpdateTools.cs`.
2. **Refusing rather than guessing.** The tool binds to that list before it runs anything. If anything is missing or different, the tool refuses with a message naming what's missing, and every other tool keeps working.
3. **A test against the real Playnite.** `PlayniteInternalsContractTests` reads `Playnite.dll` with Mono.Cecil, as metadata, because Playnite is 32-bit and can't be loaded into the test process. CI downloads the Playnite release the extension targets. Every Monday, and on every push, a second job checks the newest release, so a breaking Playnite update fails a build before it reaches a user.

## Playnite 11

Playnite 11 doesn't load Playnite 10 extensions, so a new version of this extension will be needed for it, whatever happens to these internals.
