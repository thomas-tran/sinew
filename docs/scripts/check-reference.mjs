// Fails when a name documented on a reference page no longer exists in the code.
// Checks: packages.md against src/**/*.csproj, metrics.md against sinew.* instrument names in src/,
// configuration.md property names against the C# sources, analyzers.md diagnostic IDs against src/.
// Usage (from docs): node scripts/check-reference.mjs
import { readFileSync, readdirSync, statSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const docs = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const repo = resolve(docs, '..')

function walk(dir, ext, out = []) {
  for (const name of readdirSync(dir)) {
    if (name === 'obj' || name === 'bin' || name === 'node_modules') continue
    const full = join(dir, name)
    if (statSync(full).isDirectory()) walk(full, ext, out)
    else if (name.endsWith(ext)) out.push(full)
  }
  return out
}

const src = join(repo, 'src')
const cs = walk(src, '.cs').map((f) => readFileSync(f, 'utf8')).join('\n')
const read = (p) => readFileSync(join(docs, p), 'utf8')
const problems = []

const unpackaged = ['Sinew.Generators', 'Sinew.Analyzers', 'Sinew.Analyzers.CodeFixes']
const packageIds = walk(src, '.csproj')
  .map((f) => f.split(/[\\/]/).pop().replace('.csproj', ''))
  .filter((id) => !unpackaged.includes(id))
const documented = new Set([...read('reference/packages.md').matchAll(/^\| `(Sinew[\w.]*)` \|/gm)].map((m) => m[1]))
for (const id of packageIds) if (!documented.has(id)) problems.push(`packages.md: packable project ${id} has no row`)
for (const id of documented) {
  if (!packageIds.includes(id) && !unpackaged.includes(id)) problems.push(`packages.md: ${id} has no project`)
}

const codeMetrics = new Set([...cs.matchAll(/Create(?:Counter|Histogram|UpDownCounter|ObservableGauge)(?:<\w+>)?\(\s*"(sinew\.[a-z_.]+)"/g)].map((m) => m[1]))
const docMetrics = new Set([...read('reference/metrics.md').matchAll(/^\| `(sinew\.[a-z_.]+)` \|/gm)].map((m) => m[1]))
for (const m of docMetrics) if (!cs.includes(`"${m}"`)) problems.push(`metrics.md: ${m} is not registered in code`)
for (const m of codeMetrics) {
  if (!docMetrics.has(m)) problems.push(`metrics.md: ${m} is registered in code but not documented`)
}

for (const m of read('reference/configuration.md').matchAll(/^\| `(\w+)` \| (?:`[^`]*`|delegate)[^|]*\|/gm)) {
  if (!new RegExp(`\\b${m[1]}\\b`).test(cs)) problems.push(`configuration.md: property ${m[1]} not found in src`)
}

for (const m of new Set([...read('reference/analyzers.md').matchAll(/\bSNW\d{4}\b/g)].map((x) => x[0]))) {
  if (!cs.includes(`"${m}"`)) problems.push(`analyzers.md: ${m} is not defined in code`)
}

if (problems.length) {
  console.error(problems.join('\n'))
  process.exit(1)
}
console.log('reference pages match the code')
