// Fails when a getting-started, handler or publishing page carries a C# sample that is not pulled from the compiled
// samples project, or when a snippet import points at a file or region that does not exist.
//
// Why the second check: VitePress prints the whole file when a region name is wrong, so a typo would
// publish a page full of unrelated code and still build.
//
// Usage: node scripts/check-samples.mjs [page.md ...]   (run from the docs folder; no arguments checks the default pages)
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const csharpLanguages = new Set(['csharp', 'cs', 'c#'])

export function defaultPages(root = docsRoot) {
  const handlers = readdirSync(join(root, 'guide', 'handlers'))
    .filter((name) => name.endsWith('.md'))
    .sort()
    .map((name) => join(root, 'guide', 'handlers', name))
  const conceptPages = readdirSync(join(root, 'concepts'))
    .filter((name) => name.endsWith('.md'))
    .sort()
    .map((name) => join(root, 'concepts', name))
  // The publishing, consumer host, EF Core store and Storage Queues pages are written only from compiled samples; the other messaging, store and transport pages still carry planned designs.
  return [
    join(root, 'introduction', 'getting-started.md'),
    ...handlers,
    join(root, 'guide', 'messaging', 'publishing-integration-events.md'),
    join(root, 'guide', 'messaging', 'consumer-host.md'),
    join(root, 'guide', 'stores', 'entity-framework-core.md'),
    join(root, 'guide', 'stores', 'first-start.md'),
    join(root, 'guide', 'transports', 'azure-storage-queues.md'),
    join(root, 'guide', 'transports', 'azure-service-bus.md'),
    join(root, 'guide', 'transports', 'azure-functions.md'),
    join(root, 'guide', 'security', 'encryption.md'),
    join(root, 'guide', 'security', 'key-vault.md'),
    join(root, 'guide', 'durability', 'claim-check.md'),
    join(root, 'guide', 'cloud', 'azure-container-apps.md'),
    join(root, 'guide', 'stores', 'cosmos-db.md'),
    join(root, 'guide', 'transports', 'azure-event-hubs.md'),
    join(root, 'guide', 'cloud', 'azure-monitor.md'),
    join(root, 'guide', 'messaging', 'scheduling.md'),
    join(root, 'guide', 'durability', 'idempotency-receipts.md'),
    join(root, 'guide', 'messaging', 'wire-profiles-and-interop.md'),
    join(root, 'guide', 'messaging', 'direct-publish.md'),
    join(root, 'guide', 'messaging', 'telemetry.md'),
    join(root, 'guide', 'security', 'entra-app-only.md'),
    join(root, 'guide', 'messaging', 'consumer-lifecycle.md'),
    join(root, 'guide', 'messaging', 'batch-processing.md'),
    join(root, 'guide', 'messaging', 'ordered-processing.md'),
    join(root, 'guide', 'messaging', 'retention.md'),
    join(root, 'guide', 'samples', 'aspire-shop.md'),
    join(root, 'guide', 'messages.md'),
    join(root, 'guide', 'configuration.md'),
    join(root, 'guide', 'workflows.md'),
    join(root, 'guide', 'testing.md'),
    join(root, 'guide', 'diagnostics.md'),
    join(root, 'guide', 'http.md'),
    join(root, 'guide', 'sagas.md'),
    join(root, 'guide', 'durability', 'idempotency.md'),
    join(root, 'use-cases', 'ecommerce', 'index.md'),
    join(root, 'use-cases', 'ecommerce', 'part-2-order-access.md'),
    join(root, 'use-cases', 'ecommerce', 'part-3-stock-reservation.md'),
    join(root, 'use-cases', 'ecommerce', 'part-4-fulfilment-recovery.md'),
    join(root, 'use-cases', 'refunds-with-an-ai-assistant.md'),
    ...conceptPages,
  ]
}

// The same marker shapes VitePress accepts for a region name.
function regionMarkers(name) {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  return {
    start: new RegExp(`^(//\\s?#?region|<!--\\s?#?region|#\\s?region)\\s+${escaped}\\b`),
    end: new RegExp(`^(//\\s?#?endregion|<!--\\s?#?endregion|#\\s?endregion)\\s+${escaped}\\b`),
  }
}

function hasRegion(file, name) {
  const { start, end } = regionMarkers(name)
  const lines = readFileSync(file, 'utf8').split(/\r?\n/).map((line) => line.trim())
  const from = lines.findIndex((line) => start.test(line))
  return from >= 0 && lines.slice(from + 1).some((line) => end.test(line))
}

/** Returns the problems of one page as { file, line, message } objects. */
export function checkPage(page, root = docsRoot) {
  const problems = []
  const lines = readFileSync(page, 'utf8').split(/\r?\n/)
  let fence = null

  lines.forEach((text, index) => {
    const line = index + 1
    const opening = /^\s*(`{3,}|~{3,})\s*([^\s{`]*)/.exec(text)
    if (fence === null && opening) {
      fence = { marker: opening[1][0], length: opening[1].length }
      if (csharpLanguages.has(opening[2].toLowerCase())) {
        problems.push({ file: page, line, message: 'inline C# block; move the code into samples/DocSamples and include it with <<< @/../samples/DocSamples/File.cs#region{csharp}' })
      }
      return
    }

    if (fence !== null) {
      const closing = new RegExp(`^\\s*${fence.marker}{${fence.length},}\\s*$`)
      if (closing.test(text)) {
        fence = null
      }
      return
    }

    const include = /^<<<\s+(\S+?)(?:#([\w-]+))?(?:\{[^}]*\})?\s*(?:\[.*\])?\s*$/.exec(text)
    if (include) {
      const target = include[1].replace(/^@/, root)
      if (!existsSync(target)) {
        problems.push({ file: page, line, message: `snippet file not found: ${include[1]}` })
      } else if (include[2] && !hasRegion(target, include[2])) {
        problems.push({ file: page, line, message: `region '${include[2]}' not found in ${include[1]}` })
      }
    }
  })

  return problems
}

export function checkPages(pages = defaultPages(), root = docsRoot) {
  return pages.flatMap((page) => checkPage(page, root))
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const pages = process.argv.length > 2 ? process.argv.slice(2).map((p) => resolve(p)) : defaultPages()
  const problems = checkPages(pages)
  for (const { file, line, message } of problems) {
    console.error(`${file}:${line}: ${message}`)
  }
  if (problems.length > 0) {
    console.error(`${problems.length} problem(s) in ${pages.length} page(s).`)
    process.exit(1)
  }
  console.log(`${pages.length} pages checked: every C# sample comes from a compiled samples project.`)
}
