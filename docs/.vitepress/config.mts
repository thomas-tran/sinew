import { execSync } from 'node:child_process'
import { defineConfig } from 'vitepress'

// The version the site documents. A release build sets SINEW_DOCS_VERSION (for example 1.0.0-rc.1); otherwise it is the newest
// v* tag the checkout can see, and until a first release tag exists the site says it documents the unreleased develop branch.
// The short commit is shown too, because the pages are checked against a commit (the 'verified' field), not only a version.
function git(args: string): string {
  try {
    return execSync(`git ${args}`, { stdio: ['ignore', 'pipe', 'ignore'] }).toString().trim()
  } catch {
    return ''
  }
}
const tagged = (process.env.SINEW_DOCS_VERSION ?? git('describe --tags --match "v*" --abbrev=0')).replace(/^v/, '')
const commit = git('rev-parse --short HEAD')
const versionLabel = tagged ? `v${tagged}` : 'Unreleased'
const versionNote = tagged ? `Sinew ${tagged}` : 'Sinew, unreleased (develop branch)'

const base = process.env.DOCS_BASE ?? '/'
const siteOrigin = process.env.DOCS_ORIGIN ?? 'https://thomas-tran.github.io'
const siteDescription =
  'Sinew is an Apache-2.0 library for .NET 10 or later: a MediatR alternative with source-generated dispatch, access control on every route, and a transactional outbox for event-driven messaging.'

// The absolute address of a page. Search engines need an absolute canonical URL, and cleanUrls drops the .html suffix.
function pageUrl(relativePath: string): string {
  const path = relativePath.replace(/(^|\/)index\.md$/, '$1').replace(/\.md$/, '')
  return `${siteOrigin}${base}${path}`
}

const softwareSourceCode = {
  '@context': 'https://schema.org',
  '@type': 'SoftwareSourceCode',
  name: 'Sinew',
  description: siteDescription,
  codeRepository: 'https://github.com/thomas-tran/sinew',
  programmingLanguage: 'C#',
  runtimePlatform: '.NET 10 or later',
  license: 'https://www.apache.org/licenses/LICENSE-2.0',
  url: pageUrl('index.md')
}

// Sinew documentation site.
// Build locally:  npm --prefix docs ci  &&  npm --prefix docs run dev. CI sets DOCS_BASE for the GitHub Pages sub-path.
export default defineConfig({
  base,
  title: 'Sinew',
  titleTemplate: ':title | Sinew for .NET',
  description: siteDescription,
  cleanUrls: true,
  sitemap: { hostname: `${siteOrigin}${base}` },
  head: [
    ['link', { rel: 'icon', href: `${base}favicon.ico` }],
    ['meta', { property: 'og:site_name', content: 'Sinew' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:image', content: `${siteOrigin}${base}sinew-social.png` }],
    ['meta', { property: 'og:image:width', content: '1200' }],
    ['meta', { property: 'og:image:height', content: '630' }],
    ['meta', { name: 'twitter:card', content: 'summary_large_image' }]
  ],
  // Per-page head tags that depend on the page: the canonical address, the social title and description, and, on the home page,
  // the structured description of the library.
  transformPageData(pageData) {
    const url = pageUrl(pageData.relativePath)
    const title = pageData.frontmatter.title ?? pageData.title
    const description = pageData.frontmatter.description ?? pageData.description
    const head = (pageData.frontmatter.head ??= [])
    head.push(
      ['link', { rel: 'canonical', href: url }],
      ['meta', { property: 'og:url', content: url }],
      ['meta', { property: 'og:title', content: title }],
      ['meta', { property: 'og:description', content: description }]
    )
    if (pageData.relativePath === 'index.md') {
      pageData.titleTemplate = false
      head.push(['script', { type: 'application/ld+json' }, JSON.stringify(softwareSourceCode)])
    }
  },
  lastUpdated: true,
  markdown: {
    config(md) {
      // The generated diagrams under /diagrams are static files, not VitePress pages. The client router opens an internal link as a
      // page and, finding none, shows its 404 page, even though the file is deployed. A link with target="_blank" is not routed, so
      // every markdown link into /diagrams opens the file itself in a new tab.
      const fallback = md.renderer.rules.link_open ?? ((tokens, i, options, _env, self) => self.renderToken(tokens, i, options))
      md.renderer.rules.link_open = (tokens, i, options, env, self) => {
        const href = tokens[i].attrGet('href') ?? ''
        if (href.startsWith('/diagrams/')) {
          // The base path is added here because VitePress leaves a link that already has a target alone.
          tokens[i].attrSet('href', (process.env.DOCS_BASE ?? '/').replace(/\/$/, '') + href)
          tokens[i].attrSet('target', '_blank')
          tokens[i].attrSet('rel', 'noopener')
        }
        return fallback(tokens, i, options, env, self)
      }
    }
  },
  srcExclude: ['_authoring/**', 'architecture/**', 'engineering/**', 'scripts/**', 'node_modules/**', 'README.md'],
  // VitePress checks that a linked page exists, not its #fragment; scripts/check-anchors.mjs checks those after the build.
  ignoreDeadLinks: [/^\/diagrams\//],
  themeConfig: {
    logo: '/sinew-icon.png',
    nav: [
      { text: 'Introduction', link: '/introduction/what-is-sinew' },
      { text: 'Concepts', link: '/concepts/' },
      { text: 'Tutorials', link: '/tutorials/' },
      { text: 'Use cases', link: '/use-cases/' },
      { text: 'Guides', link: '/guide/' },
      { text: 'Operations', link: '/operations/' },
      { text: 'Reference', link: '/reference/' },
      { text: 'Design', link: '/design/' },
      {
        text: versionLabel,
        items: [
          { text: tagged ? `Documents Sinew ${tagged}` : 'Documents the unreleased develop branch', link: '/introduction/target-frameworks' },
          { text: 'Changelog', link: 'https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md' },
          { text: 'Supported .NET versions', link: '/introduction/target-frameworks' },
          { text: 'NuGet packages', link: '/reference/packages' }
        ]
      }
    ],
    footer: {
      message: 'Released under the Apache-2.0 licence.',
      copyright: `${versionNote}${commit ? `, documentation built from commit ${commit}` : ''}`
    },
    search: { provider: 'local' },
    outline: [2, 3],
    // One sidebar for the whole site, so the reading order is the same on every page.
    sidebar: {
      '/introduction/': siteSidebar(),
      '/concepts/': siteSidebar(),
      '/tutorials/': siteSidebar(),
      '/use-cases/': siteSidebar(),
      '/guide/': siteSidebar(),
      '/operations/': siteSidebar(),
      '/reference/': siteSidebar(),
      '/design/': siteSidebar(),
      '/adr/': siteSidebar()
    }
  }
})

const repo = 'https://github.com/thomas-tran/sinew/blob/develop'

function siteSidebar() {
  return [
    {
      text: '1. Introduction',
      collapsed: false,
      items: [
        { text: 'What is Sinew?', link: '/introduction/what-is-sinew' },
        { text: 'Key capabilities', link: '/introduction/capabilities' },
        { text: 'Choosing Sinew', link: '/introduction/choosing' },
        { text: 'MediatR alternatives for .NET', link: '/introduction/mediatr-alternative' },
        { text: 'MediatR vs Sinew', link: '/introduction/mediatr-vs-sinew' },
        { text: 'Migrating from MediatR', link: '/introduction/from-mediatr' },
        { text: 'Migrating from MassTransit', link: '/introduction/from-masstransit' },
        { text: 'Migrating from Mediator.Net', link: '/introduction/from-mediator-net' },
        { text: 'From Wolverine, MassTransit, NServiceBus', link: '/introduction/from-wolverine' },
        { text: 'Supported .NET versions', link: '/introduction/target-frameworks' },
        { text: 'Getting started (install and first run)', link: '/introduction/getting-started' },
        { text: 'Build from source (contributors)', link: '/introduction/build-from-source' },
        { text: 'Learning path', link: '/introduction/learning-path' }
      ]
    },
    {
      text: '2. Concepts',
      collapsed: true,
      items: [
        { text: 'Concept map', link: '/concepts/' },
        { text: 'Overview of the vocabulary', link: '/introduction/concepts' },
        { text: 'Message, contract and envelope', link: '/concepts/message' },
        { text: 'Handler', link: '/concepts/handler' },
        { text: 'Dispatcher and pipeline', link: '/concepts/dispatcher-and-pipeline' },
        { text: 'Outbox', link: '/concepts/outbox' },
        { text: 'Relay', link: '/concepts/relay' },
        { text: 'Inbox and idempotency', link: '/concepts/inbox-and-idempotency' },
        { text: 'Sagas', link: '/concepts/sagas' },
        { text: 'Ordering and batching', link: '/concepts/ordering-and-batching' },
        { text: 'Transports', link: '/concepts/transports' },
        { text: 'Stores', link: '/concepts/stores' },
        { text: 'Multi-tenancy', link: '/concepts/multi-tenancy' },
        { text: 'Security model', link: '/concepts/security-model' },
        { text: 'Architecture overview', link: '/architecture' }
      ]
    },
    {
      text: '3. Tutorials',
      collapsed: true,
      items: [
        { text: 'Track overview', link: '/tutorials/' },
        { text: '1. First handler', link: '/introduction/getting-started' },
        { text: '2. Add the pipeline', link: '/tutorials/add-the-pipeline' },
        { text: '3. Reliable messaging with the outbox', link: '/tutorials/reliable-messaging-with-the-outbox' },
        { text: '4. Consume with the inbox', link: '/tutorials/consume-with-the-inbox' },
        { text: '5. A saga across services', link: '/tutorials/a-saga-across-services' },
        { text: '6. Run on Azure Storage Queues', link: '/tutorials/run-on-azure-queues' }
      ]
    },
    {
      text: '4. Use cases',
      collapsed: true,
      items: [
        { text: 'Overview', link: '/use-cases/' },
        { text: 'Reliable order placement', link: '/use-cases/reliable-order-placement' },
        { text: 'Order fulfilment saga', link: '/use-cases/order-fulfilment-saga' },
        { text: 'Migrating from MediatR', link: '/use-cases/migrating-from-mediatr' },
        { text: 'Refunds with an AI assistant', link: '/use-cases/refunds-with-an-ai-assistant' },
        {
          text: 'E-commerce series',
          collapsed: true,
          items: [
            { text: '1. Build a reliable order flow', link: '/use-cases/ecommerce/' },
            { text: '2. Order access', link: '/use-cases/ecommerce/part-2-order-access' },
            { text: '3. Stock reservation', link: '/use-cases/ecommerce/part-3-stock-reservation' },
            { text: '4. Fulfilment recovery', link: '/use-cases/ecommerce/part-4-fulfilment-recovery' }
          ]
        }
      ]
    },
    {
      text: '5. How-to guides',
      collapsed: true,
      items: [
        { text: 'Overview', link: '/guide/' },
        {
          text: 'Set up',
          collapsed: true,
          items: [
            { text: 'Configuration', link: '/guide/configuration' },
            { text: 'Messages', link: '/guide/messages' },
            { text: 'Hosting (Aspire, serverless, modular monolith)', link: '/guide/hosting' },
            { text: 'Testing', link: '/guide/testing' },
            { text: 'Aspire shop sample', link: '/guide/samples/aspire-shop' },
            { text: 'Aspire shop design', link: '/guide/samples/aspire-shop-design' }
          ]
        },
        {
          text: 'Handle messages in a process',
          collapsed: true,
          items: [
            { text: 'Handlers', link: '/guide/handlers/' },
            { text: 'Local events', link: '/guide/handlers/events' },
            { text: 'Streaming', link: '/guide/handlers/streaming' },
            { text: 'Middleware', link: '/guide/handlers/middleware' },
            { text: 'Validation', link: '/guide/handlers/validation' },
            { text: 'Error handling', link: '/guide/handlers/error-handling' },
            { text: 'Batching', link: '/guide/handlers/batching' },
            { text: 'HTTP endpoints', link: '/guide/http' }
          ]
        },
        {
          text: 'Send messages between services',
          collapsed: true,
          items: [
            { text: 'Messaging overview', link: '/guide/messaging/' },
            { text: 'Publishing integration events', link: '/guide/messaging/publishing-integration-events' },
            { text: 'Sending and publishing', link: '/guide/messaging/sending-and-publishing' },
            { text: 'Consumer host', link: '/guide/messaging/consumer-host' },
            { text: 'Consumer lifecycle', link: '/guide/messaging/consumer-lifecycle' },
            { text: 'Batch processing', link: '/guide/messaging/batch-processing' },
            { text: 'Ordered processing', link: '/guide/messaging/ordered-processing' },
            { text: 'Scheduling and expiry', link: '/guide/messaging/scheduling' },
            { text: 'Direct publish', link: '/guide/messaging/direct-publish' },
            { text: 'Retention', link: '/guide/messaging/retention' },
            { text: 'Routing', link: '/guide/messaging/routing' },
            { text: 'Headers and metadata', link: '/guide/messaging/headers-and-metadata' },
            { text: 'Transports and conformance', link: '/guide/messaging/transports-and-conformance' },
            { text: 'Wire profiles and interop', link: '/guide/messaging/wire-profiles-and-interop' },
            { text: 'Interop acceptance suite', link: '/guide/messaging/interop-acceptance' },
            { text: 'Lightweight sagas', link: '/guide/messaging/lightweight-sagas' },
            { text: 'Idempotent delivery', link: '/guide/durability/idempotency' },
            { text: 'Idempotency receipts', link: '/guide/durability/idempotency-receipts' },
            { text: 'Quarantine (dead letters)', link: '/guide/durability/quarantine' },
            { text: 'Claim check (large payloads)', link: '/guide/durability/claim-check' }
          ]
        },
        {
          text: 'Connect infrastructure',
          collapsed: true,
          items: [
            { text: 'Store contract and in-memory', link: '/guide/stores/message-store' },
            { text: 'Create the database and tables', link: '/guide/stores/first-start' },
            { text: 'PostgreSQL message store', link: '/guide/stores/postgresql-message-store' },
            { text: 'PostgreSQL', link: '/guide/stores/postgresql' },
            { text: 'SQL Server', link: '/guide/stores/sql-server' },
            { text: 'Entity Framework Core', link: '/guide/stores/entity-framework-core' },
            { text: 'Cosmos DB', link: '/guide/stores/cosmos-db' },
            { text: 'In-memory transport', link: '/guide/transports/in-memory' },
            { text: 'Azure Service Bus', link: '/guide/transports/azure-service-bus' },
            { text: 'Azure Functions trigger', link: '/guide/transports/azure-functions' },
            { text: 'Azure Storage Queues', link: '/guide/transports/azure-storage-queues' },
            { text: 'Azure Event Hubs', link: '/guide/transports/azure-event-hubs' },
            { text: 'RabbitMQ', link: '/guide/transports/rabbitmq' },
            { text: 'Azure', link: '/guide/cloud/azure' },
            { text: 'Azure Container Apps', link: '/guide/cloud/azure-container-apps' },
            { text: 'Azure Monitor', link: '/guide/cloud/azure-monitor' }
          ]
        },
        {
          text: 'Secure it',
          collapsed: true,
          items: [
            { text: 'Access and caller identity', link: '/guide/security/access' },
            { text: 'Manifest and CI gate', link: '/guide/security/manifest' },
            { text: 'Message-body encryption', link: '/guide/security/encryption' },
            { text: 'Key Vault key provider', link: '/guide/security/key-vault' },
            { text: 'Entra app-only callers', link: '/guide/security/entra-app-only' },
            { text: 'OWASP Top 10', link: '/guide/security/owasp-top-10' }
          ]
        },
        { text: 'Using AI coding assistants', link: '/guide/ai-assistants' }
      ]
    },
    {
      text: '6. Operations',
      collapsed: true,
      items: [
        { text: 'Overview', link: '/operations/' },
        { text: 'Failure behaviour', link: '/guide/operations/failure-behaviour' },
        { text: 'Runbook: blocked outbox shard', link: '/guide/operations/outbox-runbook' },
        { text: 'Observability', link: '/guide/observability' },
        { text: 'Messaging telemetry', link: '/guide/messaging/telemetry' },
        { text: 'Diagnostics and CLI', link: '/guide/diagnostics' },
        { text: 'Admission and overload', link: '/guide/hyperscale/admission' },
        { text: 'Versions, support and changes', link: '/guide/support' }
      ]
    },
    {
      text: '7. Reference',
      collapsed: true,
      items: [
        { text: 'Overview', link: '/reference/' },
        { text: 'Configuration', link: '/reference/configuration' },
        { text: 'Metrics', link: '/reference/metrics' },
        { text: 'Packages', link: '/reference/packages' },
        { text: 'Analyzers', link: '/reference/analyzers' },
        { text: 'Glossary', link: '/reference/glossary' },
        { text: 'Changelog', link: `${repo}/CHANGELOG.md` },
        { text: 'Threat model', link: `${repo}/docs/engineering/threat-model.md` },
        { text: 'Public API review', link: `${repo}/docs/engineering/public-api-review.md` },
        { text: 'Dependency licences', link: `${repo}/docs/engineering/dependency-licences.md` },
        { text: 'Decisions for 1.0', link: `${repo}/docs/engineering/v1-decisions.md` }
      ]
    },
    {
      text: '8. Design and decision records',
      collapsed: true,
      items: [
        { text: 'Technical design overview', link: '/design/' },
        { text: 'Architecture decision records', link: '/adr/' },
        { text: 'Source generator', link: '/design/source-generator' },
        { text: 'Dispatcher and pipeline', link: '/design/dispatcher-and-pipeline' },
        { text: 'Caller identity and access', link: '/design/caller-identity-and-access' },
        { text: 'Envelope and codecs', link: '/design/envelope-and-codecs' },
        { text: 'Message store schema', link: '/design/message-store-schema' },
        { text: 'Relay', link: '/design/relay' },
        { text: 'Consumer host', link: '/design/consumer-host' },
        { text: 'Transport SPI', link: '/design/transport-spi' },
        { text: 'Sagas', link: '/design/sagas' },
        { text: 'Scheduling', link: '/design/scheduling' },
        { text: 'Admission control', link: '/design/admission-control' },
        { text: 'Multi-tenancy', link: '/design/multi-tenancy' },
        { text: 'Manifest', link: '/design/manifest' },
        { text: 'Security and threat model', link: '/design/security' },
        { text: 'Versioning and compatibility', link: '/design/versioning-and-compatibility' },
        { text: 'Testing strategy', link: '/design/testing-strategy' },
        { text: 'Configuration (not built)', link: '/design/configuration' },
        { text: 'HTTP adapter (not built)', link: '/design/http-adapter' },
        { text: 'Workflow integration (not built)', link: '/design/workflows' }
      ]
    },
    {
      text: 'Roadmap (not built)',
      collapsed: true,
      items: [
        { text: 'DynamoDB store (not built)', link: '/guide/stores/dynamodb' },
        { text: 'Other stores (not built)', link: '/guide/stores/other-stores' },
        { text: 'Kafka (not built)', link: '/guide/transports/kafka' },
        { text: 'Amazon SQS and SNS (not built)', link: '/guide/transports/amazon-sqs-sns' },
        { text: 'Google Pub/Sub (not built)', link: '/guide/transports/google-pubsub' },
        { text: 'MQTT through a bridge', link: '/guide/transports/mqtt' },
        { text: 'Dapr (not built)', link: '/guide/transports/dapr' },
        { text: 'Database queues (not built)', link: '/guide/transports/database-queues' },
        { text: 'AWS (not built)', link: '/guide/cloud/aws' },
        { text: 'Google Cloud (not built)', link: '/guide/cloud/google-cloud' },
        { text: 'Topics and broadcast (not built)', link: '/guide/messaging/topics-and-broadcast' },
        { text: 'Local queues (not built)', link: '/guide/messaging/local-queues' },
        { text: 'Request/reply (not built)', link: '/guide/messaging/request-reply' },
        { text: 'Workflows (not built)', link: '/guide/workflows' },
        { text: 'AI agents and MCP (not built)', link: '/guide/ai' },
        { text: 'Scale tiers (not built)', link: '/guide/hyperscale/scale-tiers' },
        { text: 'CDC relay (not built)', link: '/guide/hyperscale/cdc-relay' },
        { text: 'Cells and regions (not built)', link: '/guide/hyperscale/cells-and-regions' }
      ]
    }
  ]
}
