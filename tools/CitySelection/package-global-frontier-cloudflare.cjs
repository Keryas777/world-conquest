const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const zlib = require('node:zlib');

const root = path.resolve(process.argv[2] || 'data/generated/global-frontier-preview');
const output = path.resolve(process.argv[3] || path.join(root, 'cloudflare-static-assets'));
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
  'global-frontier-phase21-contact-qualification.json',
  'global-frontier-results.json',
  'global-frontier-reconstruction-summary.json',
  'global-frontier-reconstruction-ref40.geojson',
  'global-frontier-reconstruction-ref85.geojson',
  'global-frontier-reconstruction-protected.geojson',
  'global-frontier-reconstruction-adaptive.geojson'
];
const sha256 = value => crypto.createHash('sha256').update(value).digest('hex');
const gitBlobSha1 = value => crypto.createHash('sha1')
  .update(Buffer.concat([Buffer.from('blob ' + value.length + '\0'), value])).digest('hex');
const uploadHash = value => crypto.createHash('md5').update(value).digest('hex');

function read(name) {
  const file = path.join(root, name);
  if (!fs.existsSync(file)) throw new Error('Missing Phase 1.3 viewer input: ' + file);
  return fs.readFileSync(file);
}

function main() {
  const html = read('index.html');
  const source = fs.readFileSync(path.resolve('docs/global-frontier-lab.html'));
  if (html.length > 150000 || !html.equals(source) ||
      !html.includes(Buffer.from('id="phase13Panel"')) || !html.includes(Buffer.from('function renderMap()')))
    throw new Error('The packaged viewer does not match the current viewer source.');
  const inputManifestBytes = read('global-frontier-phase13-input-manifest.json');
  const inputManifest = JSON.parse(inputManifestBytes.toString('utf8'));
  const manifest = JSON.parse(read('global-frontier-inspection-manifest.json').toString('utf8'));
  if (inputManifest.status !== 'complete' || inputManifest.stage !== 'viewer-data-complete' ||
      sha256(inputManifestBytes) !== manifest.inputManifestSha256 ||
      inputManifest.branchSha !== manifest.branchSha ||
      inputManifest.variant !== manifest.variant ||
      inputManifest.sourceGraphSha256 !== manifest.sourceGraphSha256)
    throw new Error('Phase 1.3 export inputs do not match the completed qualification manifest.');

  for (const item of inputManifest.files || []) {
    const bytes = read(item.name);
    if (bytes.length !== item.bytes || sha256(bytes) !== item.sha256)
      throw new Error('Checkpoint input mismatch: ' + item.name);
  }
  const published = JSON.parse(read('voronoi-graph.json').toString('utf8'));
  const experimental = JSON.parse(read('global-frontier-experimental-voronoi-graph.json').toString('utf8'));
  if (published.cells?.length !== 9895 || experimental.cells?.length !== 9895 ||
      manifest.territoryReconstruction?.topologicallyEqualTerritoryCount !== 243 ||
      manifest.geometryCoordinateDecimals !== 9 ||
      published.cells?.length !== experimental.cells?.length ||
      sha256(read('voronoi-graph.json')) !== manifest.sourceGraphSha256)
    throw new Error('Phase 1.3 viewer inputs do not match the validated 9,895-cell / 243-territory result.');

  fs.rmSync(output, { recursive: true, force: true });
  fs.mkdirSync(output, { recursive: true });
  fs.writeFileSync(path.join(output, 'index.html'), html);
  const assets = [];
  const includedAssetNames = [
    ...assetNames,
    ...optionalAssetNames.filter(name => fs.existsSync(path.join(root, name)))
  ];
  for (const name of includedAssetNames) {
    const original = read(name);
    const compressed = zlib.gzipSync(original, { level: 9, mtime: 0 });
    if (compressed.length > 25 * 1024 * 1024)
      throw new Error('Compressed asset exceeds Cloudflare Workers static asset limit: ' + name);
    if (!zlib.gunzipSync(compressed).equals(original))
      throw new Error('Gzip round-trip failed: ' + name);
    fs.writeFileSync(path.join(output, name), compressed);
    assets.push({
      path: '/' + name,
      contentType: name.endsWith('.geojson') ? 'application/geo+json; charset=utf-8' : 'application/json; charset=utf-8',
      contentEncoding: 'gzip',
      originalBytes: original.length,
      originalSha256: sha256(original),
      compressedBytes: compressed.length,
      compressedSha256: sha256(compressed),
      uploadHash: uploadHash(compressed)
    });
  }
  const totalOriginal = assets.reduce((sum, item) => sum + item.originalBytes, 0);
  const totalCompressed = assets.reduce((sum, item) => sum + item.compressedBytes, 0);
  const largest = assets.reduce((a, b) => b.compressedBytes > a.compressedBytes ? b : a);
  process.stdout.write(JSON.stringify({
    indexBytes: html.length,
    indexGitBlobSha1: gitBlobSha1(html),
    index: {
      path: '/index.html',
      contentType: 'text/html; charset=utf-8',
      bytes: html.length,
      sha256: sha256(html),
      uploadHash: uploadHash(html)
    },
    sourceBranchSha: inputManifest.branchSha,
    cellCount: published.cells.length,
    territoryCount: manifest.territoryReconstruction.topologicallyEqualTerritoryCount,
    totalOriginalBytes: totalOriginal,
    totalCompressedBytes: totalCompressed,
    largestCompressedAsset: { path: largest.path, bytes: largest.compressedBytes },
    assets
  }, null, 2) + '\n');
}

main();


