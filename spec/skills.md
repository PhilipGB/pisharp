# Skills

Matrix: CFG-006. Fixtures: `config_resources`, `config_trust_store`, `config_skill_command`, `config_skills_edges`.

Skills load from: `<agent-dir>/skills`, `~/.agents/skills` (user); when project is trusted,
`<cwd>/.pi/skills` and `.agents/skills` in cwd and ancestors up to the git repo root (excluding
the user `~/.agents/skills`). Explicit `--skill` paths/files are loaded additionally. Unless
`--no-skills`.

Discovery per directory (entries sorted lexicographically like Node `readdirSync`): if a direct
`SKILL.md` exists, load it and do not recurse (unless ignored); otherwise recurse into
subdirectories, skipping dot entries and `node_modules`. Scan order for auto-discovered skills:
trusted project `.pi/skills`, trusted project ancestor `.agents/skills` (cwd upward to git root),
user `<agent-dir>/skills`, user `~/.agents/skills`, then explicit `--skill` paths in argument
order. Ignore files `.gitignore`, `.ignore`, `.fdignore` in scanned directories filter entries
and are inherited into subdirectories (negations supported). Name collisions: first loaded skill
wins and a diagnostic is recorded; symlink duplicates are skipped. Fixture
`config_skills_edges`. For `.pi/skills` and
`.agents/skills` explicit modes, direct root `.md` files are also standalone skills; for explicit
`--skill` paths direct `.md` files at root or a single file are accepted. Ignore files
`.gitignore`, `.ignore`, `.fdignore` in scanned directories filter entries and are inherited
into subdirectories (negations supported). Name collisions: first loaded skill wins and a
diagnostic is recorded; symlink duplicates are skipped.

Frontmatter (`--- ... ---`, YAML, normalized newlines, BOM stripped): `name` defaults to the
parent directory name; `description` is required (non-empty trimmed string) for the skill to
load; `disable-model-invocation: true` hides the skill from the model prompt; `argument-hint` is
ignored. Declared `SKILL.md` with missing/empty description is not loaded with a warning; standalone
`.md` files without description are skipped silently. Name validation warnings (max 64 chars,
lowercase a-z0-9 hyphen only, no leading/trailing/double hyphens, >1024 description) do not stop
loading.

Skills render into the `skills` system section using the XML block in reference `skills.ts`
(`<available_skills>` with `<name>`, `<description>`, `<location>`), preceded by
"The following skills provide specialized instructions for specific tasks." and tool guidance
(`read`, `bash`, or indirect). Only included when at least one visible skill exists and a read or
bash tool is available (or indirect when one is selected). `disable-model-invocation` skills are
excluded.

`/skill:<name> [args]` expands before prompt templates into:

```
<skill name="<name>" location="<abs SKILL.md>">
References are relative to <baseDir>.

<body without frontmatter, trimmed>
</skill>
```

followed by `\n\n<args trimmed>` when args are non-empty (otherwise unchanged). Unknown skills
pass through unchanged. Fixtures `config_skill_command`, `config_skills_edges` (disable-model-invocation skill still
resolves via `/skill:` command).
