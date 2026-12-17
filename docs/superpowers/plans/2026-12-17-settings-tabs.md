# Settings Tabs Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Split the settings view into four tabs (Server, Access, Permissions, Connect a client) with visible permission dependencies and short help text.

**Architecture:** Only `McpSettingsView.xaml` is rewritten; the view model keeps its properties (one computed property may be added). Playnite sets the view's `DataContext` to `McpSettingsViewModel`.

**Tech Stack:** WPF (net462), NUnit tests on the existing `UiThread` dispatcher, Windows CI.

**Spec:** `docs/superpowers/specs/2026-12-17-settings-tabs-design.md`

## Global Constraints

- No new settings, defaults, behaviour or storage changes.
- Playnite's default control styles only: no custom colours, brushes or styles.
- Tab headers exactly: `Server`, `Access`, `Permissions`, `Connect a client`.
- Dependent controls are disabled (not hidden) while "Allow modifications" is off, and keep their values.

## Review Focus

- A mistyped binding path shows an empty field with no error: every binding in every tab must resolve (Task 1 test).
- Remote panel visibility still follows `IsRemote` after moving to *Access* (Task 1 test: binding resolves; manual check in review).
- Tokens regenerated on *Access* must update the snippets on *Connect a client* (same view model properties; reviewer checks bindings are OneWay to `ClaudeCommand` etc.).
- Default Steam library must be disabled when game control is off even with modifications on (Task 1 test).
- Long tooltips must not be the only place a security warning appears (plain-HTTP warning stays visible text).

---

### Task 1: View tests, then the tabbed view

**Files:**
- Modify: `src/PlayniteMcp/McpSettingsView.xaml` (rewrite)
- Test: `tests/PlayniteMcp.Tests/SettingsViewTests.cs` (new)

**Interfaces:**
- Consumes: `McpSettingsViewModel` (all existing public properties and commands), `UiThread.Dispatcher`, `PluginTests`' plugin setup (serializer init by reflection, `TempDir`, `FakePlaynite`).

- [ ] **Step 1: Write failing tests** in `SettingsViewTests` (on `UiThread.Dispatcher`, view sized with `Measure`/`Arrange` 800x700, `DataContext` = the plugin's view model):
  - `Tabs_AreTheFourCategories`: the `TabControl`'s headers are `["Server","Access","Permissions","Connect a client"]`.
  - `EveryBinding_ResolvesAgainstTheViewModel`: selecting each tab in turn and updating layout, every non-`ElementName` `BindingExpression` in that tab is `Active` with the view model as its `DataItem`, and the bound paths are exactly the view model's declared public properties except `Endpoint`.
  - `EveryLabel_PointsAtItsControl`: every `Label` has a `Target`, so its access key works.
  - `DependentPermissions_AreDisabledWhileModificationsAreOff`: on the Permissions tab, the controls bound to `AllowGameControl`, `AllowExtensionActions`, `AllowExtensionIntegrations`, `MaxChangesPerHour`, `DefaultSteamLibrary` have `IsEnabled == false` with `AllowModifications = false`; with it true, all but `DefaultSteamLibrary` are enabled; with `AllowGameControl = true` too, `DefaultSteamLibrary` is enabled; `AllowGameControl` keeps its value when modifications go off.
- [ ] **Step 2: Build; tests fail on CI against the current view** (no `TabControl`).
- [ ] **Step 3: Rewrite the XAML** per the spec: `TabControl`, a `ScrollViewer` per tab, the Permissions sub-settings in a `StackPanel` indented 24 px with `IsEnabled="{Binding AllowModifications}"`, the Steam library row with `IsEnabled="{Binding AllowGameControl}"`, help text one or two sentences, detail in `ToolTip`.
- [ ] **Step 4: Build with `-warnaserror`; push; CI green.**
- [ ] **Step 5: Commit.**

### Task 2: Docs

**Files:** `docs/reference/settings.md`, pages naming the settings path (`grep -rl "Extensions settings" docs README.md`).

- [ ] **Step 1:** settings.md: a *Tab* column (or grouping by tab) for every setting.
- [ ] **Step 2:** where a page tells the user to turn on a setting, add the tab ("... Playnite MCP Server, **Permissions** tab").
- [ ] **Step 3: Commit.**

### Task 3: Review and release

- [ ] Subagent reviews (UX/accessibility persona on the XAML; WPF correctness persona on XAML + tests); fix findings; CI green.
- [ ] Merge PR; version PR 1.2.1; build and zip `.pext`; `gh release create v1.2.1`.
