const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { webkit, devices } = require('playwright');

const root = path.resolve('data/generated/global-frontier-preview');
const phase13 = fs.existsSync(path.join(root, 'global-frontier-inspection-manifest.json'));
const cloudflareAssets = path.resolve('data/generated/global-frontier-preview-cloudflare');
const phase13Cloudflare = phase13 && fs.existsSync(path.join(cloudflareAssets, 'index.html'));
const mime = new Map([
  ['.html', 'text/html; charset=utf-8'],
  ['.json', 'application/json; charset=utf-8'],
  ['.geojson', 'application/geo+json; charset=utf-8']
]);

async function main() {
  const requiredFiles = phase13 ? [
    'index.html',
    'phase13-standalone.html',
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
  ] : [
    'index.html',
    'voronoi-graph.json',
    'global-frontier-results.json',
    'global-frontier-reconstruction-summary.json',
    'global-frontier-reconstruction-adaptive.geojson',
    'global-frontier-reconstruction-ref40.geojson',
    'global-frontier-reconstruction-ref85.geojson',
    'global-frontier-reconstruction-protected.geojson'
  ];
  for (const file of requiredFiles) assert.ok(fs.existsSync(path.join(root, file)), `Missing preview file ${file}`);

  const graph = JSON.parse(fs.readFileSync(path.join(root, 'voronoi-graph.json'), 'utf8'));
  if (!phase13) {
    const screening = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-results.json'), 'utf8'));
    const reconstruction = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-reconstruction-summary.json'), 'utf8'));
    assert.equal(graph.cells.length, reconstruction.source.cellCount, 'Source graph and reconstruction summary must agree on cell count');
    assert.equal(reconstruction.junctions.belgiumLuxembourgReference.detected, true,
      'Worldwide junction detection must retain the validated Belgium–Luxembourg case');
    assert.equal(reconstruction.junctions.belgiumLuxembourgReference.matchingCandidate.fusionCandidate, true,
      'Repeated opposite-side transverse incidence must classify the validated Belgium–Luxembourg case as a candidate');
    assert.ok(Array.isArray(reconstruction.junctions.belgiumLuxembourgReference.matchingCandidate.proposedCommonBorderPoint),
      'A candidate must include a common point projected onto the original border');
    assert.equal(reconstruction.junctions.fusionAppliedCount, 0,
      'Potential fusion candidates must not be applied without a passing incident-cell rebuild');
    assert.ok(reconstruction.junctions.potentialRedundantPairCount < reconstruction.junctions.detectedNearbyCandidateCount,
      'The incidence classifier must preserve some close but topologically distinct pairs');
    assert.equal(reconstruction.junctions.potentialRedundantPairCount + reconstruction.junctions.preservedDistinctPairCount,
      reconstruction.junctions.detectedNearbyCandidateCount,
      'Every nearby junction pair must be classified exactly once');
    assert.ok(screening.pairs.some(pair => pair.key === 'BE-LU' && pair.nearbyFusionCandidates.some(candidate =>
      candidate.fusionCandidate && candidate.classification === 'repeated-opposite-transverse-incidence')),
    'The global candidate viewer must expose the classified Belgium–Luxembourg pair');
  } else {
    const manifest = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-inspection-manifest.json'), 'utf8'));
    const inputManifest = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-phase13-input-manifest.json'), 'utf8'));
    const experimental = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-experimental-voronoi-graph.json'), 'utf8'));
    const before = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-city-mask-inventory-before.json'), 'utf8'));
    const after = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-city-mask-inventory.json'), 'utf8'));
    const cellCoverage = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-inspection-cell-coverage.geojson'), 'utf8'));
    const worldCoverage = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-inspection-world-coverage.geojson'), 'utf8'));
    const diagnostics = JSON.parse(fs.readFileSync(path.join(root, 'global-frontier-inspection-diagnostics.geojson'), 'utf8'));
    assert.equal(graph.cells.length, 9895, 'Published graph should contain all 9,895 cities');
    assert.equal(manifest.experimentalCellGraph.actualCells, 9895, 'C# regeneration should account for all 9,895 cities');
    assert.equal(manifest.geometryCoordinateDecimals, 9, 'Phase 1.3 GeoJSON should preserve geometry precision through serialization');
    assert.equal(inputManifest.geometryCoordinateDecimals, 9, 'Input manifest should pin the Phase 1.3 coordinate precision');
    assert.equal(manifest.territoryReconstruction.reconstructedTerritories, 243, 'C# method B should reconstruct all territories');
    assert.equal(manifest.experimentalCellGraph.actualTerritories, 243, 'Experimental graph should preserve all territories');
    assert.equal(inputManifest.calculationVersion, 'method-b-phase13-v4', 'Viewer data must use the resumable single-pass coverage export pipeline');
    assert.equal(inputManifest.phase13AreaModelVersion, 'analytic-equal-area-cylindrical-lonlat-v1',
      'Input manifest must pin the additive equal-area measurement model');
    assert.equal(inputManifest.cityMaskDistanceModelVersion, 'spherical-mask-boundary-v1',
      'Input manifest must pin the spherical city-distance model');
    assert.equal(inputManifest.branchSha, manifest.branchSha, 'Input manifest must match the inspected branch SHA');
    assert.equal(cellCoverage.metadata.status, 'stage-complete', 'Per-territory coverage results must be persisted as a completed checkpoint');
    assert.equal(cellCoverage.metadata.stage, 'per-territory-cell-coverage-complete');
    assert.equal(cellCoverage.metadata.variant, manifest.variant, 'Coverage checkpoint must match the qualification variant');
    assert.equal(cellCoverage.metadata.sourceGraphSha256, manifest.sourceGraphSha256, 'Coverage checkpoint must match the source graph');
    assert.equal(cellCoverage.metadata.areaModelVersion, manifest.phase13AreaModelVersion,
      'Coverage metrics must use the area model recorded by the final manifest');
    assert.equal(cellCoverage.metadata.geometryCoordinateDecimals, 9, 'Coverage geometries should preserve Phase 1.3 coordinate precision');
    assert.equal(cellCoverage.metadata.territoryMetrics.length, 243, 'Coverage checkpoint must retain metrics for all territories');
    assert.equal(cellCoverage.features.length, cellCoverage.metadata.differenceGeometryCount,
      'Per-territory difference geometries must be persisted exactly once in their dedicated GeoJSON');
    assert.ok(cellCoverage.features.every(feature => feature.geometry && ['Polygon', 'MultiPolygon'].includes(feature.geometry.type)),
      'Per-territory coverage features must contain C#-exported polygon geometry');
    assert.equal(worldCoverage.metadata.status, 'stage-complete', 'World coverage geometry must be persisted before diagnostics');
    assert.equal(worldCoverage.features.length, worldCoverage.metadata.differenceGeometryCount,
      'Embedded world difference geometries must match their persisted count');
    if (worldCoverage.metadata.geometrySourceFile === 'global-frontier-inspection-cell-coverage.geojson') {
      assert.equal(worldCoverage.features.length, 0,
        'Disjoint territorial differences should be referenced rather than dissolved into duplicate world geometry');
      assert.equal(worldCoverage.metadata.referenceGeometryCount, cellCoverage.features.length,
        'World layer should reference every persisted per-territory difference feature');
      assert.deepEqual(worldCoverage.metadata.geometrySourceLayers, ['cell-coverage-gained', 'cell-coverage-lost']);
    } else {
      assert.ok(worldCoverage.metadata.worldAreaIdentityResidualKm2 <= 0.001,
        'Independent global differences must satisfy the world-union area identity');
    }
    assert.ok(!(cellCoverage.features.length && (diagnostics.features || []).some(feature =>
      ['cell-coverage-gained', 'cell-coverage-lost'].includes(feature.properties?.layer))),
      'Coverage polygons must not be duplicated in the general diagnostic GeoJSON');
    assert.equal(worldCoverage.metadata.variant, manifest.variant, 'World coverage result must match the qualification variant');
    assert.equal(worldCoverage.metadata.areaModelVersion, manifest.phase13AreaModelVersion,
      'World coverage metrics must use the area model recorded by the final manifest');
    assert.equal(worldCoverage.metadata.calculationVersion, inputManifest.calculationVersion,
      'World coverage must identify the same calculation version as the input manifest');
    assert.equal(worldCoverage.metadata.sourceGraphSha256, manifest.sourceGraphSha256, 'World coverage must match the source graph');
    assert.equal(worldCoverage.metadata.geometryCoordinateDecimals, 9, 'World coverage should preserve Phase 1.3 coordinate precision');
    assert.equal(worldCoverage.metadata.method, manifest.territoryCellCoverage.globalDifferenceMethod,
      'Inspection manifest and persisted global coverage result must identify the same method');
    assert.equal(worldCoverage.metadata.gainedAreaKm2, manifest.territoryCellCoverage.globalGainedAreaKm2);
    assert.equal(worldCoverage.metadata.lostAreaKm2, manifest.territoryCellCoverage.globalLostAreaKm2);
    assert.equal(new Set(experimental.cells.map(cell => cell.id)).size, 9895, 'Experimental graph should preserve unique city ids');
    assert.equal(before.cities.length, manifest.cityMaskInventory.beforeTotal, 'Before-inventory count should match its manifest');
    assert.equal(before.cities.length, 373, 'The reference audit should inventory all 373 previously identified off-mask cities');
    assert.equal(after.cities.length, manifest.cityMaskInventory.total, 'After-inventory count should match its manifest');
    assert.ok(before.cities.every(city => Number.isFinite(city.distanceMeters) && Array.isArray(city.nearestPointOnExpectedMask)),
      'Every outside-mask city should have a metric distance and nearest mask point');
    assert.equal(before.distanceModelVersion, 'spherical-mask-boundary-v1',
      'Before inventory must identify the spherical boundary distance model');
    assert.equal(after.distanceModelVersion, before.distanceModelVersion,
      'Before and after inventories must use the same distance model');
    assert.equal(manifest.phase13AreaModelVersion, 'analytic-equal-area-cylindrical-lonlat-v1');
    assert.equal(before.branchSha, manifest.branchSha, 'Before inventory must match the inspected branch SHA');
    assert.equal(after.branchSha, manifest.branchSha, 'After inventory must match the inspected branch SHA');
    assert.equal(before.sourceGraphSha256, manifest.sourceGraphSha256);
    assert.equal(after.sourceGraphSha256, manifest.sourceGraphSha256);
    assert.deepEqual(before.sourceHashes, manifest.sourceHashes);
    assert.deepEqual(after.sourceHashes, manifest.sourceHashes);
    assert.ok(before.cities.every(city => city.distanceMethod === 'minimum-spherical-distance-to-mask-boundary-great-circle-segments' &&
      city.distanceModelVersion === before.distanceModelVersion && city.earthRadiusMeters === 6371008.8 &&
      city.nearestAlternativeDistanceMethod === city.distanceMethod &&
      typeof city.distanceReliability === 'string' && Array.isArray(city.distanceReliabilityFlags)),
    'Every inventory distance must identify the spherical arc method and its geospatial limits');
    assert.ok(manifest.sourceHashes.length >= 5, 'Source datasets should be SHA-256 recorded');
  }
  const sourceById = new Map(graph.cells.map(cell => [cell.id, cell]));
  for (const method of phase13 ? [] : ['adaptive', 'ref40', 'ref85', 'protected']) {
    const collection = JSON.parse(fs.readFileSync(path.join(root, `global-frontier-reconstruction-${method}.geojson`), 'utf8'));
    assert.equal(collection.metadata.method, method, `${method} output must identify its method`);
    assert.equal(typeof collection.metadata.topologyValidated, 'boolean', `${method} must publish its topology status`);
    assert.equal(collection.metadata.cellsRegeneratedFromVoronoiCount + collection.metadata.sourceCellGeometryFallbackCount,
      graph.cells.length, `${method} must account for every regenerated or explicitly restored cell`);
    assert.equal(collection.features.length, graph.cells.length, `${method} must preserve every source city cell`);
    assert.equal(new Set(collection.features.map(feature => feature.properties.id)).size, graph.cells.length,
      `${method} must preserve unique city identifiers`);
    assert.ok(collection.features.every(feature =>
      ['Polygon', 'MultiPolygon'].includes(feature.geometry?.type) && feature.geometry.coordinates?.length > 0),
    `${method} output must contain non-empty polygonal cells`);
    const changedGeometryCount = collection.features.filter(feature =>
      JSON.stringify(feature.geometry) !== JSON.stringify(sourceById.get(feature.properties.id)?.geometry)).length;
    assert.equal(collection.metadata.cellsChangedFromSourceGeometryCount, changedGeometryCount,
      `${method} must report geometry changes against the published source cells accurately`);
    assert.equal(collection.metadata.cellsIdenticalToSourceGeometryCount + changedGeometryCount,
      graph.cells.length, `${method} source-versus-rebuild comparison must cover every cell`);
    if (collection.metadata.globalSourceContourFallback) {
      assert.equal(collection.metadata.contourSimplificationAccepted, false,
        `${method} must disclose that source contours replaced the simplified network`);
      assert.equal(collection.metadata.sourceMaskCellFallbackCount, collection.metadata.sourceCellGeometryFallbackCount,
        `${method} must distinguish per-cell source geometry fallback from source contour reuse`);
      assert.ok(collection.metadata.cellsRegeneratedFromVoronoiCount > 0,
        `${method} must still rebuild city cells when territorial contours fall back`);
      assert.notEqual(collection.metadata.topologyValidated, true,
        `${method} contour fallback must not be reported as a fully validated reconstruction`);
    }
    if (!collection.metadata.topologyValidated)
      assert.ok(collection.metadata.topologyValidationFailureReasons.length > 0,
        `${method} must explain why its topology is not validated`);
  }

  if(phase13){
    await require('../../cloudflare/world-conquest-preview/mobile-ux.test.cjs').run({
      root,cloudflareAssets:phase13Cloudflare?cloudflareAssets:null
    });
    return;
  }
  const server = http.createServer((request, response) => {
    const pathname = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
    const assetPath = pathname === '/' ? '/index.html' : pathname;
    const fileRoot = phase13Cloudflare ? cloudflareAssets : root;
    const file = path.resolve(fileRoot, `.${assetPath}`);
    if (!file.startsWith(`${fileRoot}${path.sep}`) && file !== path.join(fileRoot, 'index.html')) {
      response.writeHead(403).end();
      return;
    }
    fs.readFile(file, (error, content) => {
      if (error) { response.writeHead(404).end(); return; }
      const extension = path.extname(file);
      const headers = {
        'Content-Type': mime.get(extension) || 'application/octet-stream',
        'X-Content-Type-Options': 'nosniff',
        'Referrer-Policy': 'no-referrer',
        'X-Frame-Options': 'DENY',
        'Cross-Origin-Resource-Policy': 'same-origin',
        'Cache-Control': assetPath === '/index.html' ? 'private, no-store' : 'private, max-age=0, must-revalidate'
      };
      if (phase13Cloudflare && (extension === '.json' || extension === '.geojson')) {
        headers['Content-Encoding'] = 'gzip';
        headers['Vary'] = 'Accept-Encoding';
      }
      response.writeHead(200, headers);
      response.end(request.method === 'HEAD' ? undefined : content);
    });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));

  let browser;
  try {
    browser = await webkit.launch({ headless: true });
    const context = await browser.newContext({ ...devices['iPhone 13'], locale: 'fr-FR' });
    const page = await context.newPage();
    const errors = [];
    const dataRequests = [];
    const dataResponses = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => { if (/\.(json|geojson)(?:\?|$)/i.test(request.url())) dataRequests.push(request.url()); });
    page.on('response', response => {
      if (/\.(json|geojson)(?:\?|$)/i.test(response.url()))
        dataResponses.push({ url: response.url(), status: response.status(), headers: response.headers() });
    });
    const base = `http://127.0.0.1:${server.address().port}`;
    const initialResponse = await page.goto(`${base}/${phase13 && !phase13Cloudflare ? 'phase13-standalone.html' : ''}`);
    if (phase13Cloudflare) {
      assert.equal(initialResponse.status(), 200);
      assert.equal((await initialResponse.headers())['cache-control'], 'private, no-store');
      assert.equal((await initialResponse.headers())['x-frame-options'], 'DENY');
      assert.equal(dataRequests.some(url => /global-frontier-inspection-/.test(url)), false,
        'Phase 1.3 diagnostic layers should remain lazy until their panel is opened');
    }
    await page.waitForFunction(() => document.querySelector('#status')?.textContent.includes('cellules source'));
    if (!phase13) await page.waitForFunction(() => document.querySelectorAll('#anomaly option').length > 1);

    for (const selector of phase13
      ? ['#world', '#phase13Toggle', '#plus', '#minus', '#fit']
      : ['#world', '#pair', '#anomaly', '#reconstruct', '#plus', '#minus', '#fit'])
      assert.ok(await page.locator(selector).isVisible(), `Mobile control ${selector} must be visible`);
    for (const method of phase13 ? [] : ['#ref40', '#ref85', '#protected', '#adaptive']) {
      await page.locator(method).scrollIntoViewIfNeeded();
      await page.locator(method).click();
      assert.ok(await page.locator(method).evaluate(element => element.classList.contains('active')));
    }

    if (phase13) {
      await page.locator('#phase13Toggle').scrollIntoViewIfNeeded();
      await page.locator('#phase13Toggle').click();
      await page.waitForFunction(() => !document.querySelector('#phase13Panel')?.classList.contains('hidden'));
      await page.waitForFunction(() => document.querySelector('#phase13Metadata')?.textContent.includes('9895 cellules'));
      if (phase13Cloudflare) {
        const expectedPanelAssets = [
          'global-frontier-inspection-territories.geojson',
          'global-frontier-inspection-topology.geojson',
          'global-frontier-inspection-diagnostics.geojson',
          'global-frontier-inspection-cell-coverage.geojson',
          'global-frontier-inspection-world-coverage.geojson',
          'global-frontier-inspection-manifest.json',
          'global-frontier-city-mask-inventory-before.json',
          'global-frontier-city-mask-inventory.json'
        ];
        for (const asset of expectedPanelAssets)
          assert.ok(dataRequests.some(url => url.endsWith(`/${asset}`)),
            `Opening the Phase 1.3 panel should fetch ${asset} on demand`);
        assert.equal(dataRequests.some(url => /global-frontier-experimental-voronoi-graph\.json/.test(url)), false,
          'The large rebuilt cell graph should remain lazy until its layer is enabled');
      }
      assert.match(await page.locator('#phase13Metadata').innerText(), /SHA .*·.*243\/243 territoires égaux/);
      assert.match(await page.locator('.phase-legend').innerText(), /Distances sphériques indicatives.*hautes latitudes.*antiméridien/);
      const requiredLayers = ['published', 'sourceCells', 'baseline', 'mask', 'rebuilt', 'cells', 'cities', 'allCities', 'coast', 'borders', 'adjacency', 'overlap', 'holes', 'components', 'invalid', 'gained', 'lost', 'cellCoverageGained', 'cellCoverageLost', 'cellTerritoryGained', 'cellTerritoryLost'];
      for (const layer of requiredLayers)
        assert.equal(await page.locator(`[data-phase-layer="${layer}"]`).count(), 1, `Missing independent ${layer} viewer layer`);
      await page.locator('#phaseCategory').selectOption('cell-coverage-gained');
      assert.ok(await page.locator('#phaseAnomaly option').count() > 1,
        'Per-territory gained coverage should reuse persisted C# geometries');
      await page.locator('#phaseCategory').selectOption('cell-coverage-lost');
      assert.ok(await page.locator('#phaseAnomaly option').count() > 1,
        'Per-territory lost coverage should reuse persisted C# geometries');
      await page.locator('#phaseCategory').selectOption('');

      await page.locator('#phaseCompare').selectOption('before');
      assert.equal(await page.locator('[data-phase-layer="published"]').isChecked(), true);
      assert.equal(await page.locator('[data-phase-layer="baseline"]').isChecked(), true);
      assert.equal(await page.locator('[data-phase-layer="mask"]').isChecked(), false);
      await page.locator('#phaseCompare').selectOption('overlay');
      assert.equal(await page.locator('[data-phase-layer="baseline"]').isChecked(), true);
      assert.equal(await page.locator('[data-phase-layer="mask"]').isChecked(), true);
      await page.locator('#phaseCompare').selectOption('difference');
      assert.equal(await page.locator('[data-phase-layer="gained"]').isChecked(), true);
      assert.equal(await page.locator('[data-phase-layer="lost"]').isChecked(), true);
      await page.locator('#phaseCompare').selectOption('after');
      assert.equal(await page.locator('[data-phase-layer="baseline"]').isChecked(), false);
      assert.equal(await page.locator('[data-phase-layer="mask"]').isChecked(), true);

      await page.locator('#phaseSearch').fill('2232593');
      await page.locator('#phaseSearch').press('Enter');
      await page.waitForFunction(() => document.querySelector('#phase13Result')?.textContent.includes('GeoNames 2232593'));
      assert.match(await page.locator('#phase13Result').innerText(), /Douala/);
      assert.match(await page.locator('#phase13Result').innerText(), /territoire CM/);
      await page.locator('#phaseSearch').fill('400747');
      await page.locator('#phaseSearch').press('Enter');
      await page.waitForFunction(() => document.querySelector('#phase13Result')?.textContent.includes('GeoNames 400747'));
      assert.match(await page.locator('#phase13Result').innerText(), /Abū Mūsá|Abu Musa/i);
      assert.match(await page.locator('#phase13Result').innerText(), /territoryCode AE → IR/);
      assert.match(await page.locator('#phase13Result').innerText(), /ownerCode AE → AE/);
      await page.locator('#phaseSearch').fill('AE');
      await page.locator('#phaseSearch').press('Enter');
      await page.waitForFunction(() => document.querySelector('#phase13Result')?.textContent.includes('Masque AE'));
      await page.locator('[data-phase-layer="baseline"]').check();
      await page.locator('[data-phase-layer="baseline"]').uncheck();
      await page.locator('[data-phase-layer="gained"]').check();
      await page.locator('[data-phase-layer="gained"]').uncheck();
      for (const layer of ['cellCoverageGained', 'cellCoverageLost', 'cellTerritoryGained', 'cellTerritoryLost']) {
        await page.locator(`[data-phase-layer="${layer}"]`).check();
        await page.locator(`[data-phase-layer="${layer}"]`).uncheck();
      }
      await page.locator('[data-phase-shortcut="abu"]').click();
      const cityOutsideCategory = page.locator('#phaseCategory option[value="city-outside-mask"]');
      if (await cityOutsideCategory.count()) await page.locator('#phaseCategory').selectOption('city-outside-mask');
      const highSeverity = page.locator('#phaseSeverity option[value="high"]');
      if (await highSeverity.count()) await page.locator('#phaseSeverity').selectOption('high');
      const adjacency = page.locator('#phaseAdjacency option').nth(1);
      if (await adjacency.count()) await page.locator('#phaseAdjacency').selectOption(await adjacency.getAttribute('value'));
      await page.locator('[data-phase-layer="cells"]').check();
      await page.waitForFunction(() => document.querySelector('canvas')?.dataset.phaseCellCount === '9895');
      assert.equal(await page.locator('[data-phase-layer="cells"]').isChecked(), true);
      if (phase13Cloudflare) {
        assert.equal(dataRequests.filter(url => /global-frontier-experimental-voronoi-graph\.json/.test(url)).length, 1,
          'The rebuilt cell graph should be fetched only when its layer is enabled');
        assert.ok(dataResponses.length > 0, 'The multi-file viewer should receive its data responses');
        const deliveredAssets = dataResponses.filter(item => item.status === 200);
        assert.ok(deliveredAssets.length > 0 && deliveredAssets.every(item => item.headers['content-encoding'] === 'gzip'),
          'Every delivered JSON and GeoJSON asset should decode from a successful gzip response');
        assert.ok(deliveredAssets.some(item => item.headers['content-type']?.startsWith('application/geo+json')),
          'GeoJSON layers should retain their correct media type');
        assert.ok(deliveredAssets.some(item => item.headers['cache-control'] === 'private, max-age=0, must-revalidate'),
          'Data responses should not be shared-cacheable and should be revalidated');
        assert.ok(dataResponses.every(item => item.status === 200 ||
          /\/(global-frontier-results|global-frontier-reconstruction-summary)\.json$/.test(item.url)),
        'Only the viewer’s optional comparison summary files may be absent from this Phase 1.3 package');
      } else {
        assert.deepEqual(dataRequests, [], 'Standalone iPhone preview should embed its C# and source graph data without sibling-file requests');
      }
      await page.locator('[data-phase-layer="cells"]').uncheck();
      await page.locator('#phaseShortcuts [data-phase-shortcut="all373"]').click();
      assert.equal(await page.locator('[data-phase-layer="cities"]').isChecked(), true);
    } else {
      await page.locator('#reconstruct').scrollIntoViewIfNeeded();
      await page.locator('#reconstruct').click();
      await page.waitForFunction(() => document.querySelector('#status')?.textContent.includes('Cellules adaptive'));
      assert.match(await page.locator('#details').innerText(), /9.?895 cellules/);
      assert.match(await page.locator('#details').innerText(), /Reconstruction non validée|Contrôles topologiques réussis/);
      assert.equal(await page.locator('#reconstruct').getAttribute('aria-pressed'), 'true');
      for (const method of ['adaptive', 'ref40', 'ref85', 'protected']) {
        if (method !== 'adaptive') await page.locator(`#${method}`).click();
        await page.waitForFunction(expected => document.querySelector('#status')?.textContent.includes(`Cellules ${expected}`), method);
        assert.match(await page.locator('#status').innerText(), /9.?895 cellules/);
        assert.match(await page.locator('#status').innerText(), /repli source|topologie non validée|topologie validée/);
        assert.match(await page.locator('#details').innerText(), /Cellules expérimentales/);
      }
      await page.locator('#adaptive').click();
      await page.waitForFunction(() => document.querySelector('#status')?.textContent.includes('Cellules adaptive'));
    }

    await page.locator('#plus').click();
    await page.locator('#minus').click();
    await page.locator('#fit').click();
    await page.locator('#world').click();

    const canvas = page.locator('canvas');
    await canvas.evaluate(element => {
      const point = element.getBoundingClientRect();
      const send = (type, pointerId, x, y) => element.dispatchEvent(new PointerEvent(type, {
        pointerId, pointerType: 'touch', isPrimary: pointerId === 1,
        clientX: point.left + x, clientY: point.top + y, bubbles: true
      }));
      send('pointerdown', 1, 120, 200);
      send('pointermove', 1, 130, 210);
      send('pointerup', 1, 130, 210);
      send('pointerdown', 2, 150, 200);
      send('pointerdown', 3, 230, 200);
      send('pointermove', 3, 250, 200);
      send('pointerup', 2, 150, 200);
      send('pointerup', 3, 250, 200);
    });
    assert.equal(await canvas.getAttribute('data-last-gesture'), 'pinch');
    assert.ok(Number(await canvas.getAttribute('data-pan-count')) > 0, 'Mobile pan handler must run');
    assert.deepEqual(errors, [], `Browser errors: ${errors.join('; ')}`);
    await context.close();
    process.stdout.write(phase13
      ? `Playwright WebKit mobile passed: Phase 1.3 comparison modes, independent layers, metadata, GeoNames and territory search, Douala, Abu Musa, anomaly filters, adjacency review, regenerated cells, zoom, pan/pinch, ${phase13Cloudflare ? 'lazy multi-file gzip loading and static response headers' : 'standalone asset embedding'}, and no page errors.\n`
      : 'Playwright WebKit mobile passed: original map, four modes, adaptive reconstructed cells, anomaly list, zoom controls, pan/pinch pointer handlers, and no page errors.\n');
  } finally {
    if (browser) await browser.close();
    await new Promise(resolve => server.close(resolve));
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });


