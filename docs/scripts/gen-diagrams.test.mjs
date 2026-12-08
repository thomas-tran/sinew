import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { check, describeSource, generate, hashText, paths, splitRules, toStandaloneSvg } from './gen-diagrams.mjs'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')

const page = (label) => `<!DOCTYPE html><html><head><style>
:root, [data-theme="dark"] { --bg: #000; --text: #fff; --x-fill: #111; }
[data-theme="light"] { --bg: #fff; --text: #000; --x-fill: #eee; }
.c-box { fill: var(--x-fill); }
.t-label { fill: var(--text); }
.c-box:hover { fill: red; }
[data-theme="light"] #theme-icon { display: none; }
svg[data-preset="blueprint"] .c-box { fill: blue; }
.toolbar { color: red; }
@media (min-width: 10px) { .c-box { fill: green; } }
</style></head><body><svg viewBox="0 0 10 10"><text class="t-label">${label}</text></svg></body></html>`

// A stand-in for Archify: copies a fixed page to the output path, using the "label" of the source so edits change the output.
function fakeArchify(dir) {
  const cli = join(dir, 'fake-archify.mjs')
  writeFileSync(cli, `import { readFileSync, writeFileSync } from 'node:fs'
const [, , , source, target] = process.argv.slice(1)
writeFileSync(target, ${JSON.stringify(page('@@'))}.replace('@@', JSON.parse(readFileSync(source, 'utf8')).label))`)
  return cli
}

function workspace() {
  const root = mkdtempSync(join(tmpdir(), 'gen-diagrams-'))
  const p = paths(root)
  mkdirSync(p.sources, { recursive: true })
  mkdirSync(p.output, { recursive: true })
  writeFileSync(join(p.sources, 'one.archify.json'), JSON.stringify({ diagram_type: 'architecture', label: 'A', meta: { output: 'one.html' } }))
  return { root, p, cli: fakeArchify(root) }
}

test('splitRules returns selector and body pairs and keeps nested at-rules whole', () => {
  const rules = splitRules('/* c */ a { x: 1 } @media (m) { b { y: 2 } } c { z: 3 }')
  assert.deepEqual(rules.map(([s]) => s), ['a', '@media (m)', 'c'])
  assert.equal(rules[1][1], 'b { y: 2 }')
})

test('the standalone SVG carries both themes and only static rules', () => {
  const svg = toStandaloneSvg(page('Label'))
  assert.match(svg, /^<svg xmlns="http:\/\/www\.w3\.org\/2000\/svg"/)
  assert.match(svg, /svg \{\n {2}--bg: #000;/)
  assert.match(svg, /@media \(prefers-color-scheme: light\) \{\n {2}svg \{\n {4}--bg: #fff;/)
  assert.match(svg, /\.c-box \{ fill: var\(--x-fill\); \}/)
  assert.match(svg, /<rect width="100%" height="100%" fill="var\(--bg\)" \/>/)
  for (const dropped of [':hover', 'theme-icon', 'blueprint', 'toolbar', 'green']) assert.ok(!svg.includes(dropped), `${dropped} should be dropped`)
  assert.ok(svg.endsWith('</svg>\n'))
})

test('a page without theme blocks is rejected rather than written with wrong colours', () => {
  assert.throws(() => toStandaloneSvg('<style>.c-a{fill:red}</style><svg></svg>'), /theme variable blocks/)
})

test('line endings do not change a hash', () => {
  assert.equal(hashText('a\r\nb\r\n'), hashText('a\nb\n'))
})

test('a source must name its type and HTML output', () => {
  const { p } = workspace()
  const bad = join(p.sources, 'bad.archify.json')
  writeFileSync(bad, JSON.stringify({ meta: {} }))
  assert.throws(() => describeSource(bad), /diagram_type/)
})

test('generate writes HTML, SVG and a manifest that check accepts', () => {
  const { root, p, cli } = workspace()
  generate({ root, cli })
  assert.match(readFileSync(join(p.output, 'one.svg'), 'utf8'), /<text class="t-label">A<\/text>/)
  assert.deepEqual(check({ root }), [])
  assert.deepEqual(check({ root, rebuildWith: cli }), [])
})

test('check fails when a source changes without regenerating', () => {
  const { root, p, cli } = workspace()
  generate({ root, cli })
  writeFileSync(join(p.sources, 'one.archify.json'), JSON.stringify({ diagram_type: 'architecture', label: 'B', meta: { output: 'one.html' } }))
  assert.match(check({ root }).join('\n'), /one: the source changed/)
})

test('check fails when a generated file is edited by hand or removed', () => {
  const { root, p, cli } = workspace()
  generate({ root, cli })
  writeFileSync(join(p.output, 'one.svg'), '<svg/>')
  assert.match(check({ root }).join('\n'), /generated SVG one\.svg was edited by hand/)
  writeFileSync(join(p.output, 'one.html'), 'x')
  assert.match(check({ root }).join('\n'), /generated HTML one\.html was edited by hand/)
})

test('check fails for a source with no manifest entry and a manifest entry with no source', () => {
  const { root, p, cli } = workspace()
  assert.match(check({ root }).join('\n'), /one: no manifest entry/)
  generate({ root, cli })
  writeFileSync(join(p.sources, 'two.archify.json'), JSON.stringify({ diagram_type: 'architecture', label: 'C', meta: { output: 'two.html' } }))
  assert.match(check({ root }).join('\n'), /two: no manifest entry/)
  mkdirSync(join(root, 'gone'), { recursive: true })
  writeFileSync(p.manifest, JSON.stringify({ diagrams: { ...JSON.parse(readFileSync(p.manifest, 'utf8')).diagrams, ghost: {} } }))
  assert.match(check({ root }).join('\n'), /ghost: in the manifest but its source file is gone/)
})

test('check fails for a diagram file that no source produces', () => {
  const { root, p, cli } = workspace()
  generate({ root, cli })
  assert.deepEqual(check({ root }), [])
  writeFileSync(join(p.output, 'loose.svg'), '<svg/>')
  assert.match(check({ root }).join(' '), /loose\.svg: no source file produces it/)
})

test('the committed diagrams match their sources', () => {
  assert.deepEqual(check({ root: docsRoot }), [])
})
