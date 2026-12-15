# Keybindings

Matrix: `CFG-009`. Fixtures: `keybindings_load_cases`, `keybindings_platform_check`,
`keybindings_platform_defaults`, `migrations_commands_tools_keybindings`.

## Configuration and validation

User keybindings live in `<agentDir>/keybindings.json`, a JSON object mapping canonical action ids
(or arbitrary extra ids) to a key id string or an array of key ids. `$schema` is accepted and
ignored; entries with invalid values are dropped during load (if a parsed value is not a valid key
id string or array of key ids). Missing file yields no user bindings and no error.

Load errors keep defaults and expose an error string:
`Invalid keybindings file <path>: expected a JSON object` for a non-object root, or
`Invalid keybindings file <path>: <JSON parse error>` for malformed JSON. On reload the error
clears when the file becomes valid. Fixture `keybindings_load_cases`.

Key ids: optional modifiers `ctrl`, `shift`, `alt`, `super` (each at most once, in any combination
up to four) joined with `+`, followed by a base key: lowercase `a-z`, digit `0-9`, symbol keys
`` ` - = [ ] \ ; ' , . / ! @ # $ % ^ & * ( ) _ + | ~ { } : < > ? ``, or special keys `escape`,
`esc`, `enter`, `return`, `tab`, `space`, `backspace`, `delete`, `insert`, `clear`, `home`, `end`,
`pageUp`, `pageDown`, `up`, `down`, `left`, `right`, `f1`..`f12`.

## Defaults and platform variations

The default map contains all `tui.*` editor/input/select/alt-screen actions followed by all
`app.*` actions in the canonical fixed default order (fixture `keybindings_platform_defaults`). `tui.editor.undo` is `ctrl+-` (Linux/macOS),
`ctrl+z` on native Windows, and `alt+z` on WSL; `app.suspend` is `[]` on native Windows and
`ctrl+z` otherwise. Windows/WSL keybindings are selected by `useWindowsKeybindings`:
`platform === "win32"` or WSL (`WSL_DISTRO_NAME`, `WSL_INTEROP`, `WSLENV` set on Linux, or
`/proc/version` matching `microsoft|wsl`; `WT_SESSION` alone does not count).

Windows/WSL variations: `app.model.cycleBackward` `alt+p` (else `shift+ctrl+p`),
`app.message.followUp` `ctrl+q` (else `alt+enter`), `app.message.dequeue` `alt+q` (else `alt+up`),
`app.clipboard.pasteImage` `["alt+v","ctrl+v"]` (else `ctrl+v`),
`tui.altScreen.previousPrompt` `ctrl+up` (else `["ctrl+shift+up","ctrl+up"]`),
`tui.altScreen.nextPrompt` `ctrl+down` (else `["ctrl+shift+down","ctrl+down"]`), and
`tui.altScreen.search` `ctrl+f` (else `ctrl+shift+f`). macOS reverses `app.tree.foldOrUp` /
`app.tree.unfoldOrDown` to `["alt+left","ctrl+left"]` / `["alt+right","ctrl+right"]`.
Fixtures `keybindings_platform_check`, `keybindings_platform_defaults`.

## Merge and migration

A user binding replaces the default keys for that action; `[]` disables the action; missing user
entries keep defaults; an unknown action id stays in user bindings but resolves to no keys in
effective bindings. Effective resolved bindings contain every known action id in default order,
with a single key as a string and multiple/zero keys as arrays.

Legacy key names are migrated to namespaced ids (e.g. `cursorUp` →
`tui.editor.cursorUp`, `interrupt` → `app.interrupt`, `deleteSession` →
`app.session.delete`) in memory when loading and on disk during startup migration. When both a
legacy name and its new name exist, the new name wins. Entries are ordered by the canonical
`KEYBINDINGS` order with unknown entries sorted afterwards. Startup migration rewrites the file
as two-space JSON with a trailing newline only when a rename occurred. Fixture
`migrations_commands_tools_keybindings`.
