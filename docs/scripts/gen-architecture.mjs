// Generates docs/architecture.md from docs/architecture/Sinew-Architecture.md.
// Diagram links are rewritten to the site-root /diagrams/ folder (docs/public/diagrams).
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const source = join(here, '..', 'architecture', 'Sinew-Architecture.md');
const target = join(here, '..', 'architecture.md');

let text = readFileSync(source, 'utf8')
  .replace(/\]\(diagrams\//g, '](/diagrams/')
  .replace(/href="diagrams\//g, 'href="/diagrams/');

const header = [
  '---',
  'outline: [2, 3]',
  '---',
  '',
  '::: info Generated page',
  'This page is generated from `docs/architecture/Sinew-Architecture.md`, the source of truth for design decisions.',
  'Edit the source document and run `npm run gen`; do not edit this page.',
  ':::',
  '',
  ''
].join('\n');

writeFileSync(target, header + text, 'utf8');
console.log(`architecture.md written (${text.length} chars)`);
