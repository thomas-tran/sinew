import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { test } from 'node:test'
import { checkSite, resolveLink, scanPage, siteBase } from './check-anchors.mjs'

function siteData(base) {
  return `<script>window.__VP_SITE_DATA__=JSON.parse(${JSON.stringify(JSON.stringify({ lang: 'en-US', base }))});</script>`
}

function site(pages, base = '/') {
  const root = mkdtempSync(join(tmpdir(), 'check-anchors-'))
  for (const [page, body] of Object.entries({ 'index.html': '<h1 id="home">Home</h1>', ...pages })) {
    mkdirSync(dirname(join(root, page)), { recursive: true })
    writeFileSync(join(root, page), `<html><head>${siteData(base)}</head><body>${body}</body></html>`)
  }
  return root
}

const pages = new Set(['index.html', 'guide/http.html', 'guide/security/access.html', 'guide/index.html'])

test('a link to a heading that exists on another page passes', () => {
  const root = site({
    'guide/http.html': '<a href="/guide/security/access#caller-kind">caller</a>',
    'guide/security/access.html': '<h3 id="caller-kind">Caller kind</h3>',
  })

  assert.deepEqual(checkSite(root).problems, [])
})

test('a link to a heading that does not exist is reported with the page and the href', () => {
  const root = site({
    'guide/http.html': '<a href="/guide/security/access#caller-context">caller</a>',
    'guide/security/access.html': '<h3 id="caller-kind">Caller kind</h3>',
  })

  assert.deepEqual(checkSite(root).problems, [{ page: 'guide/http.html', href: '/guide/security/access#caller-context' }])
})

test('a same-page fragment is checked against the page itself', () => {
  const root = site({ 'guide/http.html': '<h2 id="openapi">OpenAPI</h2><a href="#openapi">a</a><a href="#open-api">b</a>' })

  assert.deepEqual(checkSite(root).problems.map((p) => p.href), ['#open-api'])
})

test('the base path the site was built with is removed before the page is looked up', () => {
  const root = site({
    'guide/http.html': '<a href="/sinew/guide/security/access#missing">a</a><a href="/sinew/guide/security/access#caller-kind">b</a>',
    'guide/security/access.html': '<h3 id="caller-kind">Caller kind</h3>',
  }, '/sinew/')

  const result = checkSite(root)

  assert.equal(result.base, '/sinew/')
  assert.deepEqual(result.problems.map((p) => p.href), ['/sinew/guide/security/access#missing'])
})

test('a link outside the base path, an external link and a link to a file that is not a page are not checked', () => {
  assert.equal(resolveLink('/other/guide/http#x', 'index.html', '/sinew/', pages), null)
  assert.equal(resolveLink('https://example.com/guide/http#x', 'index.html', '/', pages), null)
  assert.equal(resolveLink('mailto:someone@example.com#x', 'index.html', '/', pages), null)
  assert.equal(resolveLink('/diagrams/flow.svg#x', 'index.html', '/', pages), null)
})

test('links without a fragment or with an empty one are not checked', () => {
  assert.equal(resolveLink('/guide/http', 'index.html', '/', pages), null)
  assert.equal(resolveLink('/guide/http#', 'index.html', '/', pages), null)
})

test('relative links, folder links, .html links and query strings resolve to the built page', () => {
  assert.deepEqual(resolveLink('./access#a', 'guide/security/access.html', '/', pages), { page: 'guide/security/access.html', fragment: 'a' })
  assert.deepEqual(resolveLink('../http#b', 'guide/security/access.html', '/', pages), { page: 'guide/http.html', fragment: 'b' })
  assert.deepEqual(resolveLink('/guide/#c', 'index.html', '/', pages), { page: 'guide/index.html', fragment: 'c' })
  assert.deepEqual(resolveLink('/guide#d', 'index.html', '/', pages), { page: 'guide/index.html', fragment: 'd' })
  assert.deepEqual(resolveLink('/guide/http.html?x=1#e', 'index.html', '/', pages), { page: 'guide/http.html', fragment: 'e' })
})

test('percent-encoded fragments and entity-encoded attributes are decoded before comparing', () => {
  const root = site({ 'guide/http.html': '<h2 id="caf&#xE9;-&amp;-bar">x</h2><a href="#caf%C3%A9-&amp;-bar">a</a>' })

  assert.deepEqual(checkSite(root).problems, [])
})

test('ids and links inside scripts, styles and comments do not count', () => {
  const { ids, links } = scanPage('<script>var s = \'<a href="#x" id="y">\'</script><style>#z{}</style><!-- <h2 id="w"> --><p id="real">')

  assert.deepEqual([...ids], ['real'])
  assert.deepEqual(links, [])
})

test('an attribute value that contains > does not end the tag early', () => {
  const { ids, links } = scanPage('<a title="a > b" href="#after" id="kept">x</a>')

  assert.deepEqual([...ids], ['kept'])
  assert.deepEqual(links, ['#after'])
})

test('an anchor name counts as a target', () => {
  assert.ok(scanPage('<a name="legacy"></a>').ids.has('legacy'))
})

test('the base path defaults to / when the page has no site data', () => {
  assert.equal(siteBase('<html></html>'), '/')
  assert.equal(siteBase(siteData('/sinew')), '/sinew/')
})
