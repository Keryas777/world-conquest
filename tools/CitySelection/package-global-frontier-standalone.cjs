const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(process.argv[2] || 'data/generated/global-frontier-preview');
const htmlPath = path.join(root, 'index.html');
const outputPath = path.join(root, 'phase13-standalone.html');
const assetNames = [
  'voronoi-graph.json',
  'global-frontier-phase13-input-manifest.json',
  'global-frontier-inspection-manifest.json',
  'global-frontier-inspection-territories.geojson',
  'global-frontier-inspection-topology.geojson',
  'global-frontier-inspection-diagnostics.geojson',
  'global-frontier-inspection-cell-coverage.geojson',
  'global-frontier-inspection-world-coverage.geojson',
  'global-frontier-experimental-voronoi-graph.json',
  'global-frontier-city-mask-inventory-before.json',
  'global-frontier-city-mask-inventory.json'
];
const optionalAssetNames = [
  'global-frontier-phase21-candidate-voronoi-graph.json',
  'global-frontier-phase21-decision-audit.json',
  'global-frontier-phase21-contact-qualification.json'
];

function readJson(name) {
  const file = path.join(root, name);
  if (!fs.existsSync(file)) throw new Error(`Missing Phase 1.3 viewer input: ${file}`);
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

async function main() {
  const html = fs.readFileSync(htmlPath, 'utf8');
  const payload = Object.fromEntries([
    ...assetNames,
    ...optionalAssetNames.filter(name => fs.existsSync(path.join(root, name)))
  ].map(name => [name, readJson(name)]));
  const manifest = payload['global-frontier-inspection-manifest.json'];
  const inputManifest = payload['global-frontier-phase13-input-manifest.json'];
  const inputManifestBytes = fs.readFileSync(path.join(root, 'global-frontier-phase13-input-manifest.json'));
  const inputManifestSha256 = crypto.createHash('sha256').update(inputManifestBytes).digest('hex');
  if (inputManifest.status !== 'complete' || inputManifest.stage !== 'viewer-data-complete' ||
      inputManifestSha256 !== manifest.inputManifestSha256 ||
      inputManifest.branchSha !== manifest.branchSha ||
      inputManifest.variant !== manifest.variant ||
      inputManifest.sourceGraphSha256 !== manifest.sourceGraphSha256)
    throw new Error('Phase 1.3 export inputs do not match the completed qualification manifest.');
  for (const item of inputManifest.files || []) {
    const file = path.join(root, item.name);
    if (!fs.existsSync(file)) throw new Error(`Missing checkpoint input: ${file}`);
    const stat = fs.statSync(file);
    if (stat.size !== item.bytes) throw new Error(`Checkpoint input size mismatch: ${item.name}`);
    const digest = crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
    if (digest !== item.sha256) throw new Error(`Checkpoint input hash mismatch: ${item.name}`);
  }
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
