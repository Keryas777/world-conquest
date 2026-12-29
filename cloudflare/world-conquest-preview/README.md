# World Conquest private preview

The existing `world-conquest-preview` Worker serves the Phase 1.3 viewer and the qualified export from artifact 16817694122. The Worker runs before every asset request and verifies the Cloudflare Access JWT signature, issuer, audience, expiry and allowed identity. The public host is fixed in the template. Unknown paths and internal fragments are denied. Preview URLs and custom routes remain disabled.

## Viewer and data

The source is `docs/global-frontier-lab.html`. The mobile sheet does not own the map view. The viewer keeps the existing diagnostic layers and loads the large experimental cell graph only when selected. The spatial index, simplified Path2D caches and temporary overscan raster affect drawing only. The canonical GeoJSON is unchanged.

Run `tools/CitySelection/package-global-frontier-cloudflare.cjs <qualified-export-directory> <output-directory>` from the repository root. The packager checks the qualified manifests, graph hash, 9,895 cells and 243 territories, then compresses the existing files. The viewer index must match the current source. No geographic calculation is performed by this command.

The deployed Worker streams the existing compressed assets from private fragments and returns private, no-store responses. The private template placeholders must be populated from the existing Access configuration when uploading. Never commit the identity, tokens or upload JWTs.

## Qualification

The existing viewer-only workflow reuses the qualified artifact. The WebKit regression suite is `cloudflare/world-conquest-preview/mobile-ux.test.cjs`. The repeatable benchmark is `cloudflare/world-conquest-preview/performance.test.cjs`. It accepts `WC_VIEWER`, `WC_ASSETS`, `WC_BENCH_FRAMES`, `WC_BENCH_SIZES` and `WC_BENCH_GESTURES`. Install Playwright WebKit in the test environment first.

The benchmark reports animation-frame rate, frame intervals, JavaScript render and dispatch times, full and bitmap render counts, geometry and vertex counts, and heap size when the browser exposes it. It cannot measure GPU time or prove performance on a physical iPhone. Use Safari on an iPhone for the final physical check.

## Deployment and cost

The existing Worker and Access application are reused. The only allowed identity is configured privately with One-Time PIN. Static asset requests use the existing free configuration. No paid product or subscription is created. Worker requests remain subject to the account's plan and limits. See the technical journal for deployment and verification references.


## Phase 1.4 bis — qualification géographique (2026-12-25)

Qualification en lecture seule fondée sur l’artefact existant #16817694122 (SHA-256 `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`). Le candidat conserve 243 territoires et 9 895 cellules; son graphe terrestre strict contient 26 177 frontières linéaires, 322 couples de territoires, 215 composantes et 143 cellules isolées (îles et territoires éloignés inclus). Les 292 contacts tolérés sans ligne exacte ne changent pas la connectivité.

Les résidus mesurés sont 1 570 trous supplémentaires (152,79 m²) et 2 360 micro-chevauchements (156,19 m²). Ils sont documentés et acceptés provisoirement pour l’inspection/prototypage; aucun correctif géométrique mondial n’a été appliqué. Les 373 cas de villes hors masque conservent leurs identifiants, coordonnées, `territoryCode`, `ownerCode` et quotas; la règle d’ancre de jeu intérieure reste à spécifier.

Cette note n’a pas relancé de calcul géographique et ne modifie ni le Worker ni son déploiement. La PR #71 reste en brouillon. CI de référence #51205318394 : succès, étapes géographiques ignorées.
