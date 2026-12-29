// Deployment template. Replace the three quoted ACCESS placeholders with JSON-encoded
// values from the private Access configuration before uploading. Unconfigured values deny access.
// File parts correspond to qualified artifact 16817694122; see docs/global-frontier-audit.md.
const issuer="__ACCESS_ISSUER__", audience="__ACCESS_AUD__", email="__ACCESS_EMAIL__";
let keys=null, expires=0;
function bytes(s){return Uint8Array.from(atob(s.replace(/-/g,"+").replace(/_/g,"/")),c=>c.charCodeAt(0))}
async function authorized(request){
 try {
  const token=request.headers.get("cf-access-jwt-assertion"); if(!token) return false;
  const parts=token.split("."); if(parts.length!==3) return false;
  const h=JSON.parse(new TextDecoder().decode(bytes(parts[0]))), p=JSON.parse(new TextDecoder().decode(bytes(parts[1])));
  if(h.alg!=="RS256" || typeof h.kid!=="string" || p.iss!==issuer || ![p.aud].flat().includes(audience) || p.email!==email || !Number.isFinite(p.exp) || p.exp<=Date.now()/1000 || (p.nbf && p.nbf>Date.now()/1000)) return false;
  if(!keys || Date.now()>expires){const res=await fetch(issuer+"/cdn-cgi/access/certs",{redirect:"manual"}); if(!res.ok) return false; keys=(await res.json()).keys; expires=Date.now()+300000}
  const jwk=keys.find(k=>k.kid===h.kid && k.kty==="RSA"); if(!jwk) return false;
  const key=await crypto.subtle.importKey("jwk",jwk,{name:"RSASSA-PKCS1-v1_5",hash:"SHA-256"},false,["verify"]);
  return await crypto.subtle.verify("RSASSA-PKCS1-v1_5",key,bytes(parts[2]),new TextEncoder().encode(parts[0]+"."+parts[1]));
 } catch {return false}
}

const files={"/global-frontier-phase21-candidate-voronoi-graph.json":["/global-frontier-phase21-candidate-voronoi-graph.json"],"/global-frontier-phase21-decision-audit.json":["/global-frontier-phase21-decision-audit.json"],"/global-frontier-phase21-contact-qualification.json":["/global-frontier-phase21-contact-qualification.json"],"/global-frontier-results.json":["/global-frontier-results.json"],"/global-frontier-reconstruction-summary.json":["/global-frontier-reconstruction-summary.json"],"/global-frontier-reconstruction-ref40.geojson":["/global-frontier-reconstruction-ref40.geojson"],"/global-frontier-reconstruction-ref85.geojson":["/global-frontier-reconstruction-ref85.geojson"],"/global-frontier-reconstruction-protected.geojson":["/global-frontier-reconstruction-protected.geojson"],"/global-frontier-reconstruction-adaptive.geojson":["/global-frontier-reconstruction-adaptive.geojson"],"/global-frontier-city-mask-inventory-before.json":["/global-frontier-city-mask-inventory-before.json"],"/global-frontier-experimental-voronoi-graph.json":["/_wcparts/global-frontier-experimental-voronoi-graph.json.000.bin","/_wcparts/global-frontier-experimental-voronoi-graph.json.001.bin","/_wcparts/global-frontier-experimental-voronoi-graph.json.002.bin","/_wcparts/global-frontier-experimental-voronoi-graph.json.003.bin"],"/global-frontier-city-mask-inventory.json":["/global-frontier-city-mask-inventory.json"],"/global-frontier-inspection-cell-coverage.geojson":["/global-frontier-inspection-cell-coverage.geojson"],"/global-frontier-inspection-diagnostics.geojson":["/global-frontier-inspection-diagnostics.geojson"],"/global-frontier-inspection-manifest.json":["/global-frontier-inspection-manifest.json"],"/global-frontier-inspection-territories.geojson":["/_wcparts/global-frontier-inspection-territories.geojson.000.bin","/_wcparts/global-frontier-inspection-territories.geojson.001.bin","/_wcparts/global-frontier-inspection-territories.geojson.002.bin","/_wcparts/global-frontier-inspection-territories.geojson.003.bin","/_wcparts/global-frontier-inspection-territories.geojson.004.bin","/_wcparts/global-frontier-inspection-territories.geojson.005.bin","/_wcparts/global-frontier-inspection-territories.geojson.006.bin","/_wcparts/global-frontier-inspection-territories.geojson.007.bin","/_wcparts/global-frontier-inspection-territories.geojson.008.bin","/_wcparts/global-frontier-inspection-territories.geojson.009.bin","/_wcparts/global-frontier-inspection-territories.geojson.010.bin"],"/global-frontier-inspection-topology.geojson":["/_wcparts/global-frontier-inspection-topology.geojson.000.bin","/_wcparts/global-frontier-inspection-topology.geojson.001.bin","/_wcparts/global-frontier-inspection-topology.geojson.002.bin","/_wcparts/global-frontier-inspection-topology.geojson.003.bin","/_wcparts/global-frontier-inspection-topology.geojson.004.bin","/_wcparts/global-frontier-inspection-topology.geojson.005.bin"],"/global-frontier-inspection-world-coverage.geojson":["/global-frontier-inspection-world-coverage.geojson"],"/global-frontier-phase13-input-manifest.json":["/global-frontier-phase13-input-manifest.json"],"/index.html":["/index.html"],"/voronoi-graph.json":["/_wcparts/voronoi-graph.json.000.bin","/_wcparts/voronoi-graph.json.001.bin","/_wcparts/voronoi-graph.json.002.bin","/_wcparts/voronoi-graph.json.003.bin"]};
const host="world-conquest-preview.deliriousfan7.workers.dev";
export default {
 async fetch(request,env) {
  const url=new URL(request.url);
  const base={"Cache-Control":"private, no-store","X-Content-Type-Options":"nosniff","Referrer-Policy":"no-referrer","X-Frame-Options":"DENY","Cross-Origin-Resource-Policy":"same-origin"};
  if(url.hostname!==host || !(await authorized(request))) return new Response("Forbidden",{status:403,headers:base});
  if(request.method!=="GET" && request.method!=="HEAD") return new Response("Method not allowed",{status:405,headers:{...base,Allow:"GET, HEAD"}});
  const path=url.pathname==="/"?"/index.html":url.pathname;
  if(!Object.prototype.hasOwnProperty.call(files,path)) return new Response("Not found",{status:404,headers:base});
  const parts=files[path], html=path.endsWith(".html");
  const headers=new Headers(base);
  headers.set("Content-Type",html?"text/html; charset=utf-8":path.endsWith(".geojson")?"application/geo+json; charset=utf-8":"application/json; charset=utf-8");
  if(!html) headers.set("Content-Encoding","gzip");
  if(request.method==="HEAD") return new Response(null,{status:200,headers});
  let index=0, reader=null;
  const stream=new ReadableStream({
   async pull(controller) {
    try {
     while(true) {
      if(!reader) {
       if(index>=parts.length) {controller.close();return}
       const assetUrl=new URL(url.origin);assetUrl.pathname=parts[index]==="/index.html"?"/":parts[index];index++;
       const response=await env.ASSETS.fetch(new Request(assetUrl,{headers:{"Accept-Encoding":"identity"}}));
       if(!response.ok || !response.body) throw Error("Asset unavailable");
       reader=response.body.getReader();
      }
      const result=await reader.read();
      if(result.done){reader.releaseLock();reader=null;continue}
      controller.enqueue(result.value);return;
     }
    } catch(e){controller.error(e)}
   },
   async cancel(){if(reader) await reader.cancel()}
  });
  return new Response(stream,{status:200,headers,encodeBody:"manual"});
 }
};