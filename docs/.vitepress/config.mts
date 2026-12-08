import { defineConfig } from 'vitepress'

// Sinew documentation site.
// Build locally:  npm --prefix docs ci  &&  npm --prefix docs run dev. CI sets DOCS_BASE for the GitHub Pages sub-path.
export default defineConfig({
  base: process.env.DOCS_BASE ?? '/',
  title: 'Sinew',
  description: 'Governed, high-performance dispatch and messaging for .NET 10 and .NET 11',
  cleanUrls: true,
  head: [
    ['link', { rel: 'icon', href: `${process.env.DOCS_BASE ?? '/'}favicon.ico` }]
  ],
  lastUpdated: true,
  srcExclude: ['_authoring/**', 'architecture/**', 'engineering/**', 'scripts/**', 'node_modules/**', 'README.md'],
  ignoreDeadLinks: [/^\/diagrams\//],
  themeConfig: {
    logo: '/sinew-icon.png',
    nav: [
      { text: 'Introduction', link: '/introduction/what-is-sinew' },
      { text: 'Guide', link: '/guide/configuration' },
      { text: 'Technical design', link: '/design/' },
      { text: 'Reference', link: '/reference/analyzers' },
      { text: 'Architecture', link: '/architecture' }
    ],
    search: { provider: 'local' },
    outline: [2, 3],
    sidebar: {
      '/introduction/': introSidebar(),
      '/guide/': guideSidebar(),
      '/reference/': guideSidebar(),
      '/design/': designSidebar()
    }
  }
})

function introSidebar() {
  return [
    {
      text: 'Introduction',
      items: [
        { text: 'What is Sinew?', link: '/introduction/what-is-sinew' },
        { text: 'Getting started', link: '/introduction/getting-started' },
        { text: 'Concepts', link: '/introduction/concepts' },
        { text: 'Choosing Sinew', link: '/introduction/choosing' },
        { text: 'Target frameworks (.NET 10 and 11)', link: '/introduction/target-frameworks' }
      ]
    },
    {
      text: 'Migration',
      items: [
        { text: 'From MediatR', link: '/introduction/from-mediatr' },
        { text: 'From Wolverine, MassTransit, NServiceBus', link: '/introduction/from-wolverine' }
      ]
    }
  ]
}

function guideSidebar() {
  return [
    { text: 'Configuration', link: '/guide/configuration' },
    { text: 'Messages', link: '/guide/messages' },
    {
      text: 'Handlers',
      collapsed: false,
      items: [
        { text: 'Handlers', link: '/guide/handlers/' },
        { text: 'Local events', link: '/guide/handlers/events' },
        { text: 'Streaming', link: '/guide/handlers/streaming' },
        { text: 'Middleware', link: '/guide/handlers/middleware' },
        { text: 'Validation', link: '/guide/handlers/validation' },
        { text: 'Error handling', link: '/guide/handlers/error-handling' },
        { text: 'Batching', link: '/guide/handlers/batching' }
      ]
    },
    {
      text: 'Messaging',
      collapsed: false,
      items: [
        { text: 'Overview', link: '/guide/messaging/' },
        { text: 'Envelope and contracts', link: '/guide/messaging/envelope-and-contracts' },
        { text: 'Transports and conformance', link: '/guide/messaging/transports-and-conformance' },
        { text: 'Outbox and relay', link: '/guide/messaging/outbox-and-relay' },
        { text: 'Consumer and inbox', link: '/guide/messaging/consumer-and-inbox' },
        { text: 'Consumer host', link: '/guide/messaging/consumer-host' },
        { text: 'Consumer lifecycle', link: '/guide/messaging/consumer-lifecycle' },
        { text: 'Batch processing', link: '/guide/messaging/batch-processing' },
        { text: 'Ordered processing', link: '/guide/messaging/ordered-processing' },
        { text: 'Retention', link: '/guide/messaging/retention' },
        { text: 'Lightweight sagas', link: '/guide/messaging/lightweight-sagas' },
        { text: 'Publishing integration events', link: '/guide/messaging/publishing-integration-events' },
        { text: 'Sending and publishing', link: '/guide/messaging/sending-and-publishing' },
        { text: 'Routing', link: '/guide/messaging/routing' },
        { text: 'Topics and broadcast', link: '/guide/messaging/topics-and-broadcast' },
        { text: 'Partitioned sequential processing', link: '/guide/messaging/partitioning' },
        { text: 'Scheduling and expiry', link: '/guide/messaging/scheduling' },
        { text: 'Local queues', link: '/guide/messaging/local-queues' },
        { text: 'Request/reply', link: '/guide/messaging/request-reply' },
        { text: 'Headers and metadata', link: '/guide/messaging/headers-and-metadata' },
        { text: 'Wire profiles and interop', link: '/guide/messaging/wire-profiles-and-interop' },
        { text: 'Interop acceptance suite', link: '/guide/messaging/interop-acceptance' },
        { text: 'Direct publish', link: '/guide/messaging/direct-publish' },
        { text: 'Messaging telemetry', link: '/guide/messaging/telemetry' }
      ]
    },
    { text: 'Sagas', link: '/guide/sagas' },
    { text: 'Workflows', link: '/guide/workflows' },
    {
      text: 'Durability',
      collapsed: false,
      items: [
        { text: 'Outbox, inbox and relay', link: '/guide/durability/' },
        { text: 'Idempotent delivery', link: '/guide/durability/idempotency' },
        { text: 'Idempotency receipts', link: '/guide/durability/idempotency-receipts' },
        { text: 'Quarantine (dead letters)', link: '/guide/durability/quarantine' },
        { text: 'Claim check', link: '/guide/durability/claim-check' }
      ]
    },
    {
      text: 'Operations',
      collapsed: false,
      items: [
        { text: 'Failure behaviour', link: '/guide/operations/failure-behaviour' },
        { text: 'Runbook: blocked outbox shard', link: '/guide/operations/outbox-runbook' }
      ]
    },
    {
      text: 'Message stores',
      collapsed: true,
      items: [
        { text: 'Choosing a store', link: '/guide/stores/' },
        { text: 'Store contract and in-memory', link: '/guide/stores/message-store' },
        { text: 'PostgreSQL message store', link: '/guide/stores/postgresql-message-store' },
        { text: 'PostgreSQL', link: '/guide/stores/postgresql' },
        { text: 'SQL Server', link: '/guide/stores/sql-server' },
        { text: 'Entity Framework Core', link: '/guide/stores/entity-framework-core' },
        { text: 'Cosmos DB', link: '/guide/stores/cosmos-db' },
        { text: 'DynamoDB', link: '/guide/stores/dynamodb' },
        { text: 'Other stores', link: '/guide/stores/other-stores' }
      ]
    },
    {
      text: 'Transports',
      collapsed: true,
      items: [
        { text: 'Choosing a transport', link: '/guide/transports/' },
        { text: 'Azure Service Bus', link: '/guide/transports/azure-service-bus' },
        { text: 'Azure Functions trigger', link: '/guide/transports/azure-functions' },
        { text: 'Azure Storage Queues', link: '/guide/transports/azure-storage-queues' },
        { text: 'Azure Event Hubs (not built)', link: '/guide/transports/azure-event-hubs' },
        { text: 'RabbitMQ (not built)', link: '/guide/transports/rabbitmq' },
        { text: 'Kafka (not built)', link: '/guide/transports/kafka' },
        { text: 'Amazon SQS and SNS (not built)', link: '/guide/transports/amazon-sqs-sns' },
        { text: 'Google Pub/Sub (not built)', link: '/guide/transports/google-pubsub' },
        { text: 'MQTT (not built)', link: '/guide/transports/mqtt' },
        { text: 'Dapr (not built)', link: '/guide/transports/dapr' },
        { text: 'Database queues (not built)', link: '/guide/transports/database-queues' },
        { text: 'In-memory', link: '/guide/transports/in-memory' }
      ]
    },
    {
      text: 'Cloud platforms',
      collapsed: true,
      items: [
        { text: 'Azure', link: '/guide/cloud/azure' },
        { text: 'AWS (not built)', link: '/guide/cloud/aws' },
        { text: 'Google Cloud (not built)', link: '/guide/cloud/google-cloud' }
      ]
    },
    { text: 'Multi-tenancy', link: '/guide/multi-tenancy' },
    { text: 'HTTP endpoints', link: '/guide/http' },
    {
      text: 'Security',
      collapsed: true,
      items: [
        { text: 'Access and caller identity', link: '/guide/security/access' },
        { text: 'Manifest and CI gate', link: '/guide/security/manifest' },
        { text: 'Message-body encryption', link: '/guide/security/encryption' },
        { text: 'Key Vault key provider', link: '/guide/security/key-vault' },
        { text: 'Entra app-only callers', link: '/guide/security/entra-app-only' }
      ]
    },
    { text: 'AI agents and MCP', link: '/guide/ai' },
    { text: 'Using AI coding assistants', link: '/guide/ai-assistants' },
    {
      text: 'Hyperscale',
      collapsed: true,
      items: [
        { text: 'Scale tiers (not built)', link: '/guide/hyperscale/scale-tiers' },
        { text: 'Admission and overload', link: '/guide/hyperscale/admission' },
        { text: 'CDC relay (not built)', link: '/guide/hyperscale/cdc-relay' },
        { text: 'Cells and regions (not built)', link: '/guide/hyperscale/cells-and-regions' }
      ]
    },
    {
      text: 'Project and releases',
      collapsed: true,
      items: [
        { text: 'Versions, support and changes', link: '/guide/support' },
        { text: 'Changelog', link: 'https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md' },
        { text: 'Threat model', link: 'https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md' },
        { text: 'Public API review', link: 'https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/public-api-review.md' },
        { text: 'Dependency licences', link: 'https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/dependency-licences.md' },
        { text: 'Decisions for 1.0', link: 'https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-decisions.md' }
      ]
    },
    { text: 'Testing', link: '/guide/testing' },
    { text: 'Observability', link: '/guide/observability' },
    { text: 'Diagnostics and CLI', link: '/guide/diagnostics' },
    { text: 'Hosting (Aspire, serverless, modular monolith)', link: '/guide/hosting' },
    { text: 'Aspire shop sample', link: '/guide/samples/aspire-shop' },
    { text: 'Aspire shop design', link: '/guide/samples/aspire-shop-design' },
    {
      text: 'Reference',
      collapsed: true,
      items: [
        { text: 'Analyzers', link: '/reference/analyzers' },
        { text: 'Configuration', link: '/reference/configuration' },
        { text: 'Glossary', link: '/reference/glossary' },
        { text: 'Metrics', link: '/reference/metrics' },
        { text: 'Packages', link: '/reference/packages' }
      ]
    }
  ]
}

function designSidebar() {
  return [
    {
      text: 'Technical design',
      items: [
        { text: 'Overview', link: '/design/' },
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
        { text: 'Testing strategy', link: '/design/testing-strategy' }
      ]
    }
  ]
}
