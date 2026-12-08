import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { checkPage, evaluate, parseFrontMatter, publishedPages, readBaseline, requiredFields } from './check-front-matter.mjs'

const valid = ['---', 'title: Outbox', 'description: How the outbox works.', 'type: concept', 'area: durability', 'verified: 0.1.0', '---', '# Outbox', ''].join('\n')
const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')

test('a page with all five fields and a valid type has no problems', () => {
  assert.deepEqual(checkPage(valid), [])
})

test('a page without front matter is reported', () => {
  assert.deepEqual(checkPage('# Title\n'), ['no front matter'])
})

test('each missing field is named', () => {
  const problems = checkPage('---\ntitle: X\ntype: guide\n---\n')
  assert.deepEqual(problems, ['missing description', 'missing area', 'missing verified'])
})

test('an empty value counts as missing', () => {
  assert.ok(checkPage(valid.replace('area: durability', 'area:')).includes('missing area'))
})

test('a type outside the allowed list is reported with the allowed values', () => {
  const [problem] = checkPage(valid.replace('type: concept', 'type: essay'))
  assert.match(problem, /'essay' is not one of concept, guide, reference, tutorial, operations, design/)
})

test('quoted values, CRLF line endings and folded descriptions are read', () => {
  const text = ['---', 'title: "Quoted: title"', 'description: >-', '  First line', '  second line', 'type: tutorial', 'area: samples', 'verified: 2026-12-07', '---', ''].join('\r\n')
  const fields = parseFrontMatter(text)
  assert.equal(fields.title, 'Quoted: title')
  assert.equal(fields.description, 'First line second line')
  assert.deepEqual(checkPage(text), [])
})

test('a dashed line later in the page is not front matter', () => {
  assert.equal(parseFrontMatter('# Title\n\n---\ntitle: X\n---\n'), null)
})

function run(pages, baseline, strict = false) {
  return evaluate({ pages: Object.keys(pages), read: (p) => pages[p], baseline, strict })
}

test('a failing page that is not on the baseline is an error', () => {
  const { errors } = run({ 'guide/new.md': '# New\n' }, [])
  assert.equal(errors.length, 1)
  assert.match(errors[0], /^guide\/new\.md: no front matter/)
})

test('a failing page on the baseline is tolerated', () => {
  const { errors, failing } = run({ 'guide/old.md': '# Old\n' }, ['guide/old.md'])
  assert.deepEqual(errors, [])
  assert.deepEqual(failing, ['guide/old.md'])
})

test('a baseline entry that now complies must be removed', () => {
  const { errors } = run({ 'guide/fixed.md': valid }, ['guide/fixed.md'])
  assert.match(errors[0], /complies now; remove it/)
})

test('a baseline entry for a page that does not exist is an error', () => {
  const { errors } = run({}, ['guide/gone.md'])
  assert.match(errors[0], /not a published page/)
})

test('strict mode ignores the baseline', () => {
  const { errors } = run({ 'guide/old.md': '# Old\n' }, ['guide/old.md'], true)
  assert.equal(errors.length, 1)
})

test('published pages skip the folders that VitePress excludes and the root README', () => {
  const root = mkdtempSync(join(tmpdir(), 'check-front-matter-'))
  for (const dir of ['guide', '_authoring', 'engineering', 'architecture', 'scripts', 'node_modules/x', 'public']) mkdirSync(join(root, dir), { recursive: true })
  for (const file of ['index.md', 'README.md', 'guide/a.md', 'guide/README.md', '_authoring/s.md', 'engineering/e.md', 'architecture/a.md', 'scripts/s.md', 'node_modules/x/n.md', 'public/p.md']) writeFileSync(join(root, file), '# x\n')
  assert.deepEqual(publishedPages(root), ['guide/README.md', 'guide/a.md', 'index.md'])
})

test('the exclusions match srcExclude in the VitePress config', () => {
  const config = readFileSync(join(docsRoot, '.vitepress', 'config.mts'), 'utf8')
  const excluded = /srcExclude:\s*\[([^\]]*)\]/.exec(config)[1].split(',').map((s) => s.trim().replace(/['"]/g, '').replace(/\/\*\*$/, ''))
  assert.deepEqual(excluded.sort(), ['README.md', '_authoring', 'architecture', 'engineering', 'node_modules', 'scripts'])
})

test('every page in the repository is either compliant or on the baseline, and the baseline has no stale entries', () => {
  const pages = publishedPages(docsRoot)
  const { errors } = evaluate({ pages, read: (p) => readFileSync(join(docsRoot, p), 'utf8'), baseline: readBaseline(), strict: false })
  assert.deepEqual(errors, [])
})

test('each page template has all five fields and the type named by its file', () => {
  for (const name of ['concept', 'guide', 'reference', 'operations']) {
    const fields = parseFrontMatter(readFileSync(join(docsRoot, '_authoring', 'templates', `${name}.md`), 'utf8'))
    assert.ok(fields, `${name}.md has front matter`)
    for (const field of requiredFields) assert.ok(fields[field], `${name}.md has ${field}`)
    assert.equal(fields.type, name)
  }
})

test('the concept template has every section STYLE.md requires, in order', () => {
  const style = readFileSync(join(docsRoot, '_authoring', 'STYLE.md'), 'utf8')
  const block = /## Required structure of a concept page\s+```\n([\s\S]*?)```/.exec(style)[1]
  const required = [...block.matchAll(/^## (.+)$/gm)].map((m) => m[1].trim())
  const template = readFileSync(join(docsRoot, '_authoring', 'templates', 'concept.md'), 'utf8')
  const present = [...template.matchAll(/^## (.+)$/gm)].map((m) => m[1].trim())
  assert.deepEqual(present.filter((h) => required.includes(h)), required)
})
