# Sinew documentation

VitePress site. Pages are Markdown files in this folder. Not part of the site build: `_authoring/` (style guide, API sheet, assumptions), `architecture/` (historical design documents) and `engineering/` (stage status, plans, reviews). The page rules are in `_authoring/STYLE.md`; the tools are described in `_authoring/README.md`.

```powershell
npm --prefix docs ci
npm --prefix docs run dev       # local preview
npm --prefix docs run build     # static HTML in docs/.vitepress/dist
```

`architecture.md` is a hand-written page. The earlier generator is gone; `architecture/Sinew-Architecture.md` and `architecture/Sinew-Implementation-Plan.md` are kept as history and are not the source of truth: the code is. Diagrams 09a to 09c in `public/diagrams/` are generated from `_authoring/diagram-sources/` by `node docs/scripts/gen-diagrams.mjs`; the older 01 to 08 diagrams have no source.
