// Fails when an internal link in the built site points at a #fragment that the target page does not have.
//
// Why: VitePress reports a link to a page that does not exist, but not a link to a heading that does not exist on a page that
// does, so renaming a heading silently breaks every link to it.
//
// It reads the built HTML, not the markdown, so the ids are the ones VitePress generated. The site base path is read from the
// site data VitePress writes into each page, so the check follows whatever DOCS_BASE the build used.
//
// Usage: node scripts/check-anchors.mjs [dist folder]   (after `vitepress build`; the default is .vitepress/dist)
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { dirname, join, relative, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')

// A start tag. Quoted attribute values may contain '>', so they are matched whole.
const tagPattern = /<([a-zA-Z][\w:-]*)((?:\s+[^\s"'>/=]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*)\s*\/?>/g
const attributePattern = /([^\s"'>/=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g

// Script, style and comment text is not markup, so an id or a link inside it does not count.
const nonMarkupPattern = /<script\b[\s\S]*?<\/script\s*>|<style\b[\s\S]*?<\/style\s*>|<!--[\s\S]*?-->/gi

const namedEntities = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: ' ' }

function decodeEntities(text) {
  return text.replace(/&(#x[\da-f]+|#\d+|[a-z]+);/gi, (entity, name) => {
    if (name[0] === '#') {
      const code = name[1] === 'x' || name[1] === 'X' ? parseInt(name.slice(2), 16) : parseInt(name.slice(1), 10)
      return String.fromCodePoint(code)
    }
    return namedEntities[name.toLowerCase()] ?? entity
  })
}

function decodeUri(text) {
  try {
    return decodeURIComponent(text)
  } catch {
    return text
  }
}

/** Returns the ids a page defines (element ids and anchor names) and the href of every link on it. */
export function scanPage(html) {
  const ids = new Set()
  const links = []
  for (const [, tag, attributes] of html.replace(nonMarkupPattern, '').matchAll(tagPattern)) {
    const values = new Map()
    for (const [, name, double, single, bare] of attributes.matchAll(attributePattern)) {
      values.set(name.toLowerCase(), decodeEntities(double ?? single ?? bare ?? ''))
    }
    if (values.has('id')) {
      ids.add(values.get('id'))
    }
    if (tag.toLowerCase() === 'a') {
      if (values.has('name')) {
        ids.add(values.get('name'))
      }
      if (values.has('href')) {
        links.push(values.get('href'))
      }
    }
  }
  return { ids, links }
}

/** The base path the site was built with, from the site data VitePress writes into each page; '/' when there is none. */
export function siteBase(html) {
  const match = /__VP_SITE_DATA__\s*=\s*JSON\.parse\(("(?:[^"\\]|\\.)*")\)/.exec(html)
  if (match) {
    try {
      const base = JSON.parse(JSON.parse(match[1])).base
      if (typeof base === 'string' && base.startsWith('/')) {
        return base.endsWith('/') ? base : `${base}/`
      }
    } catch {
      // Not the shape this script knows; fall through to the default.
    }
  }
  return '/'
}

/**
 * Resolves a link to the built page it opens and the fragment it names, or returns null when the link has no fragment, leaves the
 * site, or opens something that is not a page of this build (a static file, or a page VitePress already reports as dead).
 * @param {string} href The href as written in the page.
 * @param {string} page The linking page, relative to the dist folder with '/' separators, for example 'guide/http.html'.
 * @param {string} base The site base path, starting and ending with '/'.
 * @param {Set<string>} pages Every page of the build, in the same form as `page`.
 */
export function resolveLink(href, page, base, pages) {
  const hash = href.indexOf('#')
  if (hash < 0 || hash === href.length - 1) {
    return null
  }

  const fragment = decodeUri(href.slice(hash + 1))
  const target = href.slice(0, hash).replace(/\?.*$/, '')
  if (target === '') {
    return { page, fragment }
  }
  if (/^[a-z][a-z\d+.-]*:/i.test(target) || target.startsWith('//')) {
    return null
  }

  let path
  if (target.startsWith('/')) {
    if (!target.startsWith(base) && `${target}/` !== base) {
      return null
    }
    path = target.slice(base.length)
  } else {
    path = new URL(target, `http://site/${page}`).pathname.slice(1)
  }
  path = decodeUri(path)

  const candidates = path === '' || path.endsWith('/')
    ? [`${path}index.html`]
    : path.endsWith('.html') ? [path] : [`${path}.html`, `${path}/index.html`]
  const found = candidates.find((candidate) => pages.has(candidate))
  return found ? { page: found, fragment } : null
}

function htmlFiles(folder, root = folder) {
  return readdirSync(folder, { withFileTypes: true }).flatMap((entry) => {
    const full = join(folder, entry.name)
    if (entry.isDirectory()) {
      return htmlFiles(full, root)
    }
    return entry.name.endsWith('.html') ? [relative(root, full).split(sep).join('/')] : []
  })
}

/** Checks every page of a built site. Returns the broken links as { page, href } and the number of fragment links checked. */
export function checkSite(dist) {
  const pages = htmlFiles(dist).sort()
  const scanned = new Map(pages.map((page) => [page, scanPage(readFileSync(join(dist, page), 'utf8'))]))
  const home = pages.includes('index.html') ? 'index.html' : pages[0]
  const base = home ? siteBase(readFileSync(join(dist, home), 'utf8')) : '/'
  const known = new Set(pages)

  const problems = []
  let checked = 0
  for (const [page, { links }] of scanned) {
    for (const href of new Set(links)) {
      const target = resolveLink(href, page, base, known)
      if (!target) {
        continue
      }
      checked++
      if (!scanned.get(target.page).ids.has(target.fragment)) {
        problems.push({ page, href })
      }
    }
  }
  return { base, pages: pages.length, checked, problems }
}

function sourceName(page) {
  return page.replace(/\.html$/, '.md')
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const dist = resolve(process.argv[2] ?? join(docsRoot, '.vitepress', 'dist'))
  if (!existsSync(dist)) {
    console.error(`${dist} does not exist. Run vitepress build first.`)
    process.exit(2)
  }

  const { base, pages, checked, problems } = checkSite(dist)
  for (const { page, href } of problems) {
    console.error(`${sourceName(page)} -> ${href}`)
  }
  if (problems.length > 0) {
    console.error(`${problems.length} link(s) to a missing #fragment, in ${new Set(problems.map((p) => p.page)).size} page(s). Fix the link or the heading it names.`)
    process.exit(1)
  }
  console.log(`${checked} links with a #fragment checked on ${pages} pages (base ${base}): every target exists.`)
}
