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
