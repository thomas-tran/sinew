// Checks the front matter of every published documentation page against docs/_authoring/STYLE.md.
//
// Every published page needs: title, description, type (concept | guide | reference | tutorial | operations | design),
// area and verified. "Published" means the pages VitePress builds: every .md under docs except the folders in srcExclude of
// docs/.vitepress/config.mts.
//
// Existing pages that do not comply yet are listed in scripts/front-matter-baseline.json. In the default mode a page in the
// baseline may fail, a page not in the baseline must pass, and a baseline entry that now passes (or whose file is gone) is an
// error, so the list only ever shrinks. With --strict the baseline is ignored and every page must pass.
//
// Usage (run from the docs folder):
//   node scripts/check-front-matter.mjs                    default mode
//   node scripts/check-front-matter.mjs --strict           every page must pass, baseline ignored
//   node scripts/check-front-matter.mjs --update-baseline  rewrite the baseline to the pages that fail now
//   node scripts/check-front-matter.mjs page.md ...        check only these pages (paths relative to docs or absolute)
import { existsSync, readFileSync, readdirSync, writeFileSync } from 'node:fs'
import { dirname, join, relative, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const baselineFile = join(docsRoot, 'scripts', 'front-matter-baseline.json')

export const pageTypes = ['concept', 'guide', 'reference', 'tutorial', 'operations', 'design']
export const requiredFields = ['title', 'description', 'type', 'area', 'verified']

// Mirrors srcExclude in .vitepress/config.mts; the config test in check-front-matter.test.mjs keeps the two in step.
const excludedFolders = ['_authoring', 'architecture', 'engineering', 'scripts', 'node_modules', '.vitepress', 'public']
const excludedRootFiles = ['README.md']

/** Published pages as docs-relative paths with forward slashes, sorted. */
export function publishedPages(root = docsRoot) {
  const found = []
  const walk = (dir) => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const full = join(dir, entry.name)
      const rel = relative(root, full).split(sep).join('/')
      if (entry.isDirectory()) {
        if (!excludedFolders.includes(rel)) walk(full)
      } else if (entry.name.endsWith('.md') && !excludedRootFiles.includes(rel)) {
        found.push(rel)
      }
    }
  }
  walk(root)
  return found.sort()
}

/** Returns the top-level scalar fields of a page's front matter, or null when the page has none. Not a full YAML parser. */
export function parseFrontMatter(text) {
  const match = /^﻿?---[ \t]*\r?\n([\s\S]*?)\r?\n---[ \t]*(?:\r?\n|$)/.exec(text)
  if (!match) return null
  const fields = {}
  const lines = match[1].split(/\r?\n/)
  for (let i = 0; i < lines.length; i++) {
    const key = /^([A-Za-z_][\w-]*):[ \t]*(.*)$/.exec(lines[i])
    if (!key) continue
    let value = key[2].trim()
    if (/^[>|][+-]?$/.test(value)) {
      const block = []
      while (i + 1 < lines.length && /^[ \t]+\S/.test(lines[i + 1])) block.push(lines[++i].trim())
      value = block.join(' ')
    }
    fields[key[1]] = value.replace(/^(["'])(.*)\1$/, '$2').trim()
  }
  return fields
}

/** Returns the problems of one page as strings (empty when the page complies). */
export function checkPage(text) {
  const fields = parseFrontMatter(text)
  if (fields === null) return ['no front matter']
  const problems = []
  for (const name of requiredFields) {
    if (!fields[name]) problems.push(`missing ${name}`)
  }
  if (fields.type && !pageTypes.includes(fields.type)) {
    problems.push(`type '${fields.type}' is not one of ${pageTypes.join(', ')}`)
  }
  return problems
}

export function readBaseline(file = baselineFile) {
  return existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')).pages : []
}

/**
 * Compares the pages with the baseline and returns { errors, failing }.
 * `failing` is every page that does not comply, whether or not the baseline allows it.
 */
export function evaluate({ pages, read, baseline, strict }) {
  const errors = []
  const failing = []
  const allowed = new Set(strict ? [] : baseline)

  for (const page of pages) {
    const problems = checkPage(read(page))
    if (problems.length > 0) {
      failing.push(page)
      if (!allowed.has(page)) errors.push(`${page}: ${problems.join('; ')}`)
    } else if (allowed.has(page)) {
      errors.push(`${page}: complies now; remove it from scripts/front-matter-baseline.json`)
    }
  }
  const known = new Set(pages)
  for (const page of allowed) {
    if (!known.has(page)) errors.push(`${page}: listed in the baseline but is not a published page; remove it from scripts/front-matter-baseline.json`)
  }
  return { errors, failing }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2)
  const strict = args.includes('--strict')
  const named = args.filter((a) => !a.startsWith('--')).map((a) => relative(docsRoot, resolve(docsRoot, a)).split(sep).join('/'))
  const pages = named.length > 0 ? named : publishedPages()
  const read = (page) => readFileSync(join(docsRoot, page), 'utf8')

  if (args.includes('--update-baseline')) {
    const { failing } = evaluate({ pages: publishedPages(), read, baseline: [], strict: true })
    writeFileSync(baselineFile, JSON.stringify({ pages: failing }, null, 2) + '\n', 'utf8')
    console.log(`Baseline written: ${failing.length} page(s) do not comply yet.`)
    process.exit(0)
  }

  const baseline = readBaseline().filter((page) => named.length === 0 || pages.includes(page))
  const { errors, failing } = evaluate({ pages, read, baseline, strict })
  for (const message of errors) console.error(message)
  if (errors.length > 0) {
    console.error(`${errors.length} front matter problem(s) in ${pages.length} page(s)${strict ? ' (strict)' : ''}.`)
    process.exit(1)
  }
  const tolerated = failing.length
  console.log(`${pages.length} page(s) checked${strict ? ' (strict)' : ''}: ${pages.length - tolerated} comply, ${tolerated} on the baseline.`)
}
