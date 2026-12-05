# Sinew documentation

VitePress site. Pages are Markdown files in this folder. Not part of the site build: `_authoring/` (style guide, canonical API sheet, assumptions), `architecture/` (source documents and diagrams), `engineering/` (stage and test plans).

```powershell
npm --prefix docs ci
npm --prefix docs run dev       # local preview
npm --prefix docs run build     # static HTML in docs/.vitepress/dist
```

`architecture.md` is generated from `architecture/Sinew-Architecture.md` by `npm run gen` (diagram links rewritten to `/diagrams/`). Edit the source document, not the generated page. Diagram HTML in `public/diagrams/` is copied from `architecture/diagrams/`.
