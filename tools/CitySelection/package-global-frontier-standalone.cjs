const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(process.argv[2] || 'data/generated/global-frontier-preview');
const htmlPath = path.join(root, 'index.html');
const outputPath = path.join(root, 'phase13-standalone.html');
const assetNames = [
  'voronoi-graph.json',
  'global-frontier-inspection-manifest.json',
  'global-frontier-inspection-territories.geojson',
  'global-frontier-inspection-topology.geojson',
  'global-frontier-inspection-diagnostics.geojson',
  'global-frontier-experimental-voronoi-graph.json',
  'global-frontier-city-mask-inventory-before.json',
  'global-frontier-city-mask-inventory.json'
];

function readJson(name) {
  const file = path.join(root, name);
  if (!fs.existsSync(file)) throw new Error(`Missing Phase 1.3 viewer input: ${file}`);
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

async function main() {
  const html = fs.readFileSync(htmlPath, 'utf8');
  const payload = Object.fromEntries(assetNames.map(name => [name, readJson(name)]));
  const manifest = payload['global-frontier-inspection-manifest.json'];
  if (payload['voronoi-graph.json'].cells?.length !== 9895 ||
      payload['global-frontier-experimental-voronoi-graph.json'].cells?.length !== 9895 ||
      manifest.territoryReconstruction?.topologicallyEqualTerritoryCount !== 243)
    throw new Error('Standalone viewer inputs do not match the 9,895-cell / 243-territory qualification manifest.');
  const json = JSON.stringify(payload)
    .replace(/</g, '\\u003c')
    .replace(/\u2028/g, '\\u2028')
    .replace(/\u2029/g, '\\u2029');
  const marker = '<script>\n  function fetchData';
  if (!html.includes(marker)) throw new Error('Cannot find viewer data loader insertion point.');
  const standalone = html.replace(marker,
    `<script>\n  globalThis.WORLD_CONQUEST_PHASE13_EMBEDDED=${json};\n  function fetchData`);
  fs.writeFileSync(outputPath, standalone);
  const bytes = fs.statSync(outputPath).size;
  const sha256 = crypto.createHash('sha256').update(fs.readFileSync(outputPath)).digest('hex');
  process.stdout.write(`Phase 1.3 standalone HTML: ${bytes} bytes; SHA-256 ${sha256}; embedded ${assetNames.length} C# / source graph files.\n`);
}

main().catch(error => { console.error(error); process.exitCode = 1; });
