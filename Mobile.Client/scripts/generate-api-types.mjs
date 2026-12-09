// Regenerates src/api/schema.d.ts from the hub OpenAPI contract.
// Usage: npm run api:types           (uses openapi/commandcenter.openapi.json)
//        OPENAPI_URL=http://host:5000/openapi/v1.json npm run api:types
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

const local = join(process.cwd(), 'openapi', 'commandcenter.openapi.json');
let source = local;

if (process.env.OPENAPI_URL) {
  const response = await fetch(process.env.OPENAPI_URL);
  if (!response.ok) throw new Error(`OpenAPI fetch failed: HTTP ${response.status}`);
  const text = await response.text();
  JSON.parse(text);
  source = join(process.cwd(), 'openapi', 'commandcenter.live.openapi.json');
  writeFileSync(source, text);
  console.log(`Downloaded ${process.env.OPENAPI_URL} -> ${source}`);
}

execFileSync(process.platform === 'win32' ? 'npx.cmd' : 'npx', [
  '--yes',
  'openapi-typescript@7.13.0',
  source,
  '-o',
  join('src', 'api', 'schema.d.ts'),
], { stdio: 'inherit' });
