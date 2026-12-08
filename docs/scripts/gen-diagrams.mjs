// Generates the diagram files in docs/public/diagrams from the sources in docs/_authoring/diagram-sources.
//
// A source is an Archify JSON file (`<name>.archify.json`). Archify renders it to a self-contained interactive HTML page with an
// inline SVG. This script keeps the HTML, writes the SVG as a separate standalone file with light and dark colours that follow
// `prefers-color-scheme`, and records SHA-256 hashes in `diagram-sources/manifest.json`.
//
// Usage (run from the docs folder):
//   node scripts/gen-diagrams.mjs                 render every source, write HTML and SVG, update the manifest
//   node scripts/gen-diagrams.mjs <name> ...      render only the named sources (file name without `.archify.json`)
//   node scripts/gen-diagrams.mjs --check         fail when a source, generated file or manifest entry is out of step; needs no Archify
//   node scripts/gen-diagrams.mjs --check --rebuild   also render every source again and compare byte for byte; needs Archify
//
// Archify is the MIT-licensed renderer used for diagrams 09a to 09c. It is not a dependency of the docs site. Point ARCHIFY_HOME
// at its folder (the one that holds bin/archify.mjs); the default is ~/.claude/skills/archify.
import { createHash } from 'node:crypto'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs'
import { homedir, tmpdir } from 'node:os'
import { basename, dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const sourceSuffix = '.archify.json'
const manifestName = 'manifest.json'

export const paths = (root = docsRoot) => ({
  sources: join(root, '_authoring', 'diagram-sources'),
  output: join(root, 'public', 'diagrams'),
  manifest: join(root, '_authoring', 'diagram-sources', manifestName),
})

/** SHA-256 of a text file with line endings normalised, so a Windows checkout and a Linux checkout agree. */
export function hashText(text) {
  return createHash('sha256').update(text.replace(/\r\n/g, '\n'), 'utf8').digest('hex')
}

const hashFile = (file) => hashText(readFileSync(file, 'utf8'))

export function listSources(root = docsRoot) {
  const dir = paths(root).sources
  return readdirSync(dir)
    .filter((name) => name.endsWith(sourceSuffix))
    .sort()
    .map((name) => ({ name: name.slice(0, -sourceSuffix.length), file: join(dir, name) }))
}

/** Reads the fields the generator needs from a source: the diagram type, the HTML output name and the quality profile. */
export function describeSource(file) {
  const json = JSON.parse(readFileSync(file, 'utf8'))
  const html = json.meta?.output
  if (typeof json.diagram_type !== 'string' || typeof html !== 'string' || !html.endsWith('.html')) {
    throw new Error(`${file}: needs "diagram_type" and "meta.output" ending in .html`)
  }
  return { type: json.diagram_type, html, svg: html.replace(/\.html$/, '.svg'), quality: json.meta.quality_profile ?? 'showcase' }
}

// ---- standalone SVG -------------------------------------------------------------------------------------------------

/** Splits a stylesheet into top-level [selector, body] pairs. At-rules are returned with their whole nested body. */
export function splitRules(css) {
  const text = css.replace(/\/\*[\s\S]*?\*\//g, '')
  const rules = []
  let from = 0
  while (from < text.length) {
    const open = text.indexOf('{', from)
    if (open < 0) break
    let depth = 1
    let end = open + 1
    while (depth > 0 && end < text.length) {
      depth += text[end] === '{' ? 1 : text[end] === '}' ? -1 : 0
      end++
    }
    rules.push([text.slice(from, open).trim(), text.slice(open + 1, end - 1).trim()])
    from = end
  }
  return rules
}

const themeVariables = (body) => body.split(';').map((d) => d.trim()).filter((d) => d.startsWith('--')).join(';\n  ')

/**
 * Builds a standalone SVG from an Archify HTML page. Dark colours are the default; light colours apply under
 * `prefers-color-scheme: light`. Only static rules are kept: hover, focus, viewer state and the non-default presets are dropped
 * because a standalone SVG has no toolbar or script.
 */
export function toStandaloneSvg(html) {
  const start = html.indexOf('<svg')
  const end = html.indexOf('</svg>')
  if (start < 0 || end < start) throw new Error('no inline <svg> found in the generated HTML')
  let svg = html.slice(start, end + 6)

  const css = [...html.matchAll(/<style[^>]*>([\s\S]*?)<\/style>/g)].map((m) => m[1]).join('\n')
  const rules = splitRules(css).filter(([selector]) => !selector.startsWith('@') || /^@keyframes\s+archify-/.test(selector))
  const dark = rules.find(([s]) => /^:root\s*,\s*\[data-theme="dark"\]$/.test(s))
  const light = rules.find(([s]) => s === '[data-theme="light"]')
  if (!dark || !light) throw new Error('theme variable blocks not found in the generated HTML')

  const staticRule = ([selector]) =>
    !selector.startsWith('@') &&
    /(^|,)\s*(svg|\.c-|\.t-|\.a-|\.m-)/.test(selector) &&
    !/data-|:hover|:focus|#theme-icon/.test(selector)
  const body = rules.filter(staticRule).map(([s, b]) => `${s} { ${b} }`).join('\n')
  const keyframes = rules.filter(([s]) => s.startsWith('@')).map(([s, b]) => `${s} { ${b} }`).join('\n')

  const style = [
    'svg {',
    `  ${themeVariables(dark[1])};`,
    '}',
    '@media (prefers-color-scheme: light) {',
    '  svg {',
    `    ${themeVariables(light[1]).replace(/\n {2}/g, '\n    ')};`,
    '  }',
    '}',
    body,
    keyframes,
  ].filter(Boolean).join('\n')

  svg = svg.replace('<svg ', '<svg xmlns="http://www.w3.org/2000/svg" ')
  // The page background (a grid on a dark or light fill) is a CSS variable too, so the SVG stays opaque and readable in both themes.
  svg = svg.replace(/(<svg[^>]*>)/, `$1\n<style>\n${style}\n</style>\n<rect width="100%" height="100%" fill="var(--bg)" />`)
  return svg.replace(/[ \t]+$/gm, '') + '\n'
}

// ---- Archify --------------------------------------------------------------------------------------------------------

export function findArchify(env = process.env) {
  const home = env.ARCHIFY_HOME ?? join(homedir(), '.claude', 'skills', 'archify')
  const cli = join(home, 'bin', 'archify.mjs')
  if (!existsSync(cli)) {
    throw new Error(`Archify not found at ${cli}. Install it or set ARCHIFY_HOME to its folder. --check needs no Archify.`)
  }
  return cli
}

/** Renders one source with Archify into outDir and returns the HTML text. */
export function renderHtml(cli, source, info, outDir) {
  const target = join(outDir, info.html)
  execFileSync(process.execPath, [cli, 'render', info.type, source, target, '--quality', info.quality], { stdio: ['ignore', 'pipe', 'pipe'] })
  return readFileSync(target, 'utf8')
}

// ---- generate -------------------------------------------------------------------------------------------------------

export function readManifest(root = docsRoot) {
  const { manifest } = paths(root)
  return existsSync(manifest) ? JSON.parse(readFileSync(manifest, 'utf8')) : { diagrams: {} }
}

export function generate({ root = docsRoot, names = [], cli = findArchify() } = {}) {
  const p = paths(root)
  const sources = listSources(root).filter((s) => names.length === 0 || names.includes(s.name))
  const unknown = names.filter((n) => !sources.some((s) => s.name === n))
  if (unknown.length > 0) throw new Error(`unknown diagram source(s): ${unknown.join(', ')}`)

  const manifest = readManifest(root)
  const scratch = mkdtempSync(join(tmpdir(), 'sinew-diagrams-'))
  try {
    mkdirSync(p.output, { recursive: true })
    for (const source of sources) {
      const info = describeSource(source.file)
      const html = renderHtml(cli, source.file, info, scratch)
      const svg = toStandaloneSvg(html)
      writeFileSync(join(p.output, info.html), html, 'utf8')
      writeFileSync(join(p.output, info.svg), svg, 'utf8')
      manifest.diagrams[source.name] = {
        source: basename(source.file),
        sourceSha256: hashFile(source.file),
        html: info.html,
        htmlSha256: hashText(html),
        svg: info.svg,
        svgSha256: hashText(svg),
      }
      console.log(`${source.name}: ${info.html}, ${info.svg}`)
    }
  } finally {
    rmSync(scratch, { recursive: true, force: true })
  }
  writeFileSync(p.manifest, JSON.stringify({ diagrams: sortKeys(manifest.diagrams) }, null, 2) + '\n', 'utf8')
  return sources.length
}

const sortKeys = (o) => Object.fromEntries(Object.entries(o).sort(([a], [b]) => a.localeCompare(b)))

// ---- check ----------------------------------------------------------------------------------------------------------

/** Returns problems as strings. Without `rebuildWith` it compares recorded hashes only. */
export function check({ root = docsRoot, rebuildWith = null } = {}) {
  const p = paths(root)
  const problems = []
  const manifest = readManifest(root).diagrams
  const sources = listSources(root)

  for (const source of sources) {
    const entry = manifest[source.name]
    if (!entry) {
      problems.push(`${source.name}: no manifest entry; run: node scripts/gen-diagrams.mjs ${source.name}`)
      continue
    }
    const info = describeSource(source.file)
    if (entry.html !== info.html || entry.svg !== info.svg) problems.push(`${source.name}: output names in the manifest differ from meta.output; regenerate`)
    if (hashFile(source.file) !== entry.sourceSha256) problems.push(`${source.name}: the source changed since the files were generated; regenerate`)
    for (const [kind, name, sha] of [['HTML', entry.html, entry.htmlSha256], ['SVG', entry.svg, entry.svgSha256]]) {
      const file = join(p.output, name)
      if (!existsSync(file)) problems.push(`${source.name}: generated ${kind} ${name} is missing; regenerate`)
      else if (hashFile(file) !== sha) problems.push(`${source.name}: generated ${kind} ${name} was edited by hand or is stale; regenerate`)
    }
    if (rebuildWith) {
      const scratch = mkdtempSync(join(tmpdir(), 'sinew-diagrams-'))
      try {
        const html = renderHtml(rebuildWith, source.file, info, scratch)
        const svg = toStandaloneSvg(html)
        if (hashText(html) !== entry.htmlSha256) problems.push(`${source.name}: rendering the source again gives different HTML than ${entry.html}; regenerate`)
        if (hashText(svg) !== entry.svgSha256) problems.push(`${source.name}: rendering the source again gives different SVG than ${entry.svg}; regenerate`)
      } finally {
        rmSync(scratch, { recursive: true, force: true })
      }
    }
  }
  for (const name of Object.keys(manifest)) {
    if (!sources.some((s) => s.name === name)) problems.push(`${name}: in the manifest but its source file is gone; remove the entry and the generated files`)
  }
  for (const file of unsourcedDiagrams(root)) {
    problems.push(`${file}: no source file produces it; add a source in _authoring/diagram-sources or delete the file`)
  }
  return problems
}

/** Diagrams in the output folder that no source produces (hand-made or older). `check` reports each one as a problem. */
export function unsourcedDiagrams(root = docsRoot) {
  const p = paths(root)
  const made = new Set(Object.values(readManifest(root).diagrams).flatMap((d) => [d.html, d.svg]))
  return readdirSync(p.output).filter((n) => /\.(html|svg)$/.test(n) && !made.has(n)).sort()
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2)
  const flags = new Set(args.filter((a) => a.startsWith('--')))
  const names = args.filter((a) => !a.startsWith('--'))
  try {
    if (flags.has('--check')) {
      const problems = check({ rebuildWith: flags.has('--rebuild') ? findArchify() : null })
      problems.forEach((m) => console.error(m))
      if (problems.length > 0) {
        console.error(`${problems.length} diagram problem(s).`)
        process.exit(1)
      }
      const count = listSources().length
      console.log(`${count} diagram source(s) match their generated files${flags.has('--rebuild') ? ' (re-rendered)' : ''}.`)
    } else {
      console.log(`${generate({ names })} diagram(s) generated.`)
    }
  } catch (error) {
    console.error(error.message)
    process.exit(1)
  }
}
