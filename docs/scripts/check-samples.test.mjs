import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { checkPage, checkPages, defaultPages } from './check-samples.mjs'

function workspace() {
  const root = mkdtempSync(join(tmpdir(), 'check-samples-'))
  mkdirSync(join(root, 'samples'))
  writeFileSync(join(root, 'samples', 'Shop.cs'), ['// #region place-order', 'var x = 1;', '// #endregion place-order', ''].join('\n'))
  return root
}

function page(root, body) {
  const file = join(root, 'page.md')
  writeFileSync(file, body)
  return file
}

test('an inline csharp fence is reported with its line number', () => {
  const root = workspace()
  const file = page(root, ['# Title', '', '```csharp', 'var x = 1;', '```', ''].join('\n'))

  const problems = checkPage(file, root)

  assert.equal(problems.length, 1)
  assert.equal(problems[0].line, 3)
})

test('cs and c# fences count as C# too, and other languages do not', () => {
  const root = workspace()
  const file = page(root, ['```cs', 'a', '```', '```text', 'b', '```', '```C#', 'c', '```', '```bash', 'd', '```'].join('\n'))

  assert.deepEqual(checkPage(file, root).map((p) => p.line), [1, 7])
})

test('a csharp fence inside another fence is example text, not a sample', () => {
  const root = workspace()
  const file = page(root, ['````markdown', '```csharp', 'var x = 1;', '```', '````'].join('\n'))

  assert.equal(checkPage(file, root).length, 0)
})

test('an include of an existing region passes', () => {
  const root = workspace()
  const file = page(root, `<<< @/samples/Shop.cs#place-order{csharp}\n`)

  assert.equal(checkPage(file, root).length, 0)
})

test('an include of a missing region is reported, because VitePress would print the whole file', () => {
  const root = workspace()
  const file = page(root, `intro\n\n<<< @/samples/Shop.cs#place-ordr{csharp}\n`)

  const problems = checkPage(file, root)

  assert.equal(problems.length, 1)
  assert.equal(problems[0].line, 3)
  assert.match(problems[0].message, /place-ordr/)
})

test('an include of a missing file is reported', () => {
  const root = workspace()
  const file = page(root, `<<< @/samples/Nope.cs#place-order{csharp}\n`)

  assert.match(checkPage(file, root)[0].message, /file not found/)
})

test('the real getting-started and handler pages have no inline C# and no broken include', () => {
  assert.deepEqual(checkPages(defaultPages()), [])
})
