# World Conquest private preview

This deployment serves the validated Phase 1.3 viewer and its existing export files as Cloudflare Workers Static Assets. It does not rebuild geographic data, create a database, or add an API.

## Distribution

Run `tools/CitySelection/package-global-frontier-cloudflare.cjs <phase13-artifact-directory> <output-directory>` against the completed `global-frontier-phase13-complete` Actions artifact. It verifies the original manifests and SHA-256 values, retains the validated 9-decimal geometry, gzip-compresses each data file independently, and writes the source `index.html` without modification. The compressed bytes keep the original `.json` and `.geojson` URL names; the response headers declare gzip so Safari transparently decompresses them.

The deployment package contains only `index.html` and the eleven data files requested by the viewer. `headers.txt` is passed as the Workers Static Assets `_headers` configuration. `worker.js` returns a private 404 for unknown paths. Matching static asset requests bypass Worker execution.

## Access and URL scope

Create the Worker with `workers_dev` disabled and without routes or custom domains. Attach a Worker-level Cloudflare Access application that allows only the one email address confirmed by the owner. Use Cloudflare One-time PIN as the identity provider. Verify that anonymous requests to `/`, `/voronoi-graph.json`, and a `.geojson` layer reveal no bytes. Only then enable the Worker `workers.dev` URL and upload the static assets. Keep preview URLs disabled and do not add other domains or routes.

The Access rule targets the Worker itself, so the rule covers its workers.dev hostname and all asset paths. Do not publish the destination email, Access tokens, upload JWTs, or other credentials in this repository.

## Cost and reuse

Static asset requests and storage have no additional charge under Cloudflare Workers Static Assets. The package invokes no database, R2 bucket, paid plan, or business-logic API. Future World Conquest labs may use the same private Worker and Access boundary after an explicit data/package review; do not put unrelated project data in this preview.
