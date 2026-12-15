# How to build from source

Requires the .NET SDK 8 or newer. Visual Studio isn't needed: the project targets .NET Framework 4.6.2 through reference assemblies from NuGet.

```powershell
dotnet build src/PlayniteMcp/PlayniteMcp.csproj    # build
./scripts/deploy.ps1 -Restart                      # build, copy into Playnite's Extensions folder, restart Playnite
./scripts/pack.ps1                                 # build a Release version and pack it into dist/*.pext
dotnet test tests/PlayniteMcp.Tests                # run the tests
```

`deploy.ps1 -Restart` closes Playnite cleanly (also when it is minimized to the tray) and starts it again, because Playnite locks the extension's DLL while it runs. Add `-Configuration Release` for a Release build.

## Test options

| Variable | Effect |
|---|---|
| `PLAYNITEMCP_STRICT=1` | Also runs tests for known, still-unfixed bugs (marked `[KnownBug]`). |
| `TEST_CULTURE` | Runs the suite under another culture, for example `th-TH`. |
| `PLAYNITE_DIR` | A Playnite folder for the Playnite contract test. Without it, the test uses the installed Playnite, or is skipped if there is none. |
| `PLAYNITEMCP_REQUIRE_PLAYNITE=1` | Makes a missing Playnite fail the contract test instead of skipping it, as CI does. |
