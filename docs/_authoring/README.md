# Authoring tools

This folder is excluded from the published site. The rules are in [STYLE.md](STYLE.md). This page says how to run the tools that enforce them. Run every command from the repository root unless it says otherwise; paths are shown for that case.

| Tool | Purpose | Runs in CI |
|---|---|---|
| `docs/scripts/check-front-matter.mjs` | Every published page has `title`, `description`, `type`, `area`, `verified` | Yes, non-strict |
| `docs/scripts/gen-diagrams.mjs` | Builds SVG and interactive HTML diagrams from `diagram-sources/` | `--check` only |
| `docs/scripts/check-samples.mjs` | C# samples come from compiled projects | Yes |
| `templates/` | Starting points for concept, guide, reference and operations pages | No |
| `docs/reference/glossary.md` | The term list that decides names | Built with the site |

All scripts use only Node (22 or later) and its standard library. `npm --prefix docs ci` is needed only for the site build.

## Page templates

Copy a file from `docs/_authoring/templates/` to the new page's location and replace every `<placeholder>`. Delete the HTML comments. The templates are `concept.md`, `guide.md`, `reference.md` and `operations.md`; they follow the structure in STYLE.md. There is no template for a tutorial or a design page yet.

A template's front matter fields and the concept template's section order are tested by `check-front-matter.test.mjs`, so a change to STYLE.md that the templates do not follow fails the test.

## Front matter check

```bash
node docs/scripts/check-front-matter.mjs                    # default mode, used in CI
node docs/scripts/check-front-matter.mjs --strict           # every page must pass, the baseline is ignored
node docs/scripts/check-front-matter.mjs docs/guide/x.md    # only the named pages
node docs/scripts/check-front-matter.mjs --update-baseline  # rewrite the baseline to the pages that fail now
```

The checks:

- All five fields are present and not empty.
- `type` is one of `concept`, `guide`, `reference`, `tutorial`, `operations`, `design`.
- "Published" means every `.md` under `docs/` except the folders in `srcExclude` of `.vitepress/config.mts` (`_authoring`, `architecture`, `engineering`, `scripts`, `node_modules`) and the root `README.md`. A test keeps that list and the script in step.

The baseline `docs/scripts/front-matter-baseline.json` lists the pages that do not comply yet. In default mode:

- A page on the baseline may fail.
- A page not on the baseline must pass. A new page without front matter fails the build.
- A baseline entry that now passes, or whose file is gone, fails the build. Remove it when you fix the page; `--update-baseline` does it. The list only shrinks.

When the rewrite is finished the baseline is empty, and CI should switch to `--strict` (change the step in `.github/workflows/docs.yml` and the test `Docs_workflow_runs_the_front_matter_check_without_strict_and_the_diagram_check`).

Not checked: that `verified` is not older than the last change to the code the page documents (STYLE.md describes this); the script only checks that a value exists. `docs/architecture.md` is a hand-written page.

## Diagrams

Sources are Archify JSON files (Archify is MIT-licensed, version 2.17 was used) in `docs/_authoring/diagram-sources/`, named `<name>.archify.json`. Each names its diagram type (`diagram_type`) and output file (`meta.output`, an `.html` name). The script renders the source to the interactive HTML page and writes a standalone SVG next to it in `docs/public/diagrams/`. The 09a to 09c diagrams were made this way; the older 01 to 08 diagrams have no source and are not covered.

Archify is not an npm dependency of the site. For generating, install it and point the script at it:

```bash
export ARCHIFY_HOME=~/path/to/archify     # the folder that contains bin/archify.mjs; the default is ~/.claude/skills/archify
node docs/scripts/gen-diagrams.mjs                  # render every source
node docs/scripts/gen-diagrams.mjs 09a-aspire-shop-containers   # render one source (file name without .archify.json)
```

To add a diagram, write `docs/_authoring/diagram-sources/<name>.archify.json`, run the generator, and commit the source, the two generated files and the updated `diagram-sources/manifest.json`. Embed it as STYLE.md says: `![Alt text](/diagrams/<name>.svg)` and a link to `/diagrams/<name>.html`. Never edit a generated file by hand.

```bash
node docs/scripts/gen-diagrams.mjs --check             # CI mode; needs no Archify
node docs/scripts/gen-diagrams.mjs --check --rebuild   # also renders again and compares byte for byte; needs Archify
```

`--check` fails when:

- a source has no manifest entry, or a manifest entry has no source;
- a source changed after the files were generated (its SHA-256 differs from the manifest);
- a generated HTML or SVG file is missing, or its hash differs from the manifest (hand edit or stale file).

It also lists diagrams in `docs/public/diagrams` that have no source. Hashes are taken after normalising line endings.

Light and dark: the HTML page has a theme toggle and follows the system setting. The SVG carries both colour sets and switches with `prefers-color-scheme`, so it reads in both themes when embedded as an image. The SVG keeps only static styling: hover, focus, animation and the non-default Archify presets are dropped. Archify draws every node with a text label and gives edges text labels, so meaning does not rest on colour alone; check this when you write a source, and prefer different node types and labelled edges over colour. The script does not verify it.

## Glossary

`docs/reference/glossary.md` is a table, one row per term, in alphabetical order, with a one-sentence definition and a link to the page that explains it. Add a row in the same change that introduces a term. Check the definition against the code before you write it. Mark a term "Not built" when no code implements it.

## Tests

```bash
node --test docs/scripts/check-samples.test.mjs docs/scripts/check-front-matter.test.mjs docs/scripts/gen-diagrams.test.mjs
dotnet test --project tests/Sinew.Repository.Tests -c Release --filter-class "*WorkflowTests"
```

Before you finish a documentation change, also run `npm --prefix docs run build`. It fails on dead links.
