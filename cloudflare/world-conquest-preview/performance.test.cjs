// Repeatable WebKit emulation benchmark of existing exports. Results require physical-device validation.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http');
const {webkit,devices}=require('playwright');
const viewer=path.resolve(process.env.WC_VIEWER||'docs/global-frontier-lab.html');
const assets=path.resolve(process.env.WC_ASSETS||'data/generated/global-frontier-preview');
const frames=Number(process.env.WC_BENCH_FRAMES||60);
const sizes=(process.env.WC_BENCH_SIZES||'390x844').split(',').map(s=>s.split('x').map(Number));
const gestures=(process.env.WC_BENCH_GESTURES||'pan,zoom').split(',');
function instrument(source){
  const target=source.includes('function renderMap()')?'renderMap':'draw';
  const marker='function '+target+'(){';
  if(!source.includes(marker))throw Error('Render function not found');
  source=source.replace(marker,`function ${target}(){const t=performance.now();try{return measuredRender()}finally{
    const b=window.__bench;if(b?.armed){b.times.push(performance.now()-t);
      if(window.__wcRenderStats){const s=window.__wcRenderStats;if(s.bitmap)b.bitmap++;else b.full++}
      else b.full++;
    }}}function measuredRender(){`);
  if(target==='draw'){
    const original='points=geometry.type===\'Point\'?[geometry.coordinates]:geometry.type===\'MultiPoint\'?geometry.coordinates||[]:[];';
    if(!source.includes(original))throw Error('Legacy geometry instrumentation point not found');
    source=source.replace(original,original+`if(window.__bench?.sample){
      const b=window.__bench;b.geometries++;b.vertices+=polygons.reduce((n,r)=>n+r.length,0)+lines.reduce((n,r)=>n+r.length,0)+points.length;
    }`);
  }
  const end=source.lastIndexOf('})();');
  if(end<0)throw Error('Viewer scope not found');
  source=source.slice(0,end)+'window.__wcBenchForce=()=>draw();'+source.slice(end);
  return source.replace('</head>','<script>window.__bench={armed:false,sample:false,times:[],geometries:0,vertices:0,bitmap:0,full:0}</script></head>');
}
const html=instrument(fs.readFileSync(viewer,'utf8'));
const server=http.createServer((req,res)=>{
  const name=path.basename(new URL(req.url,'http://localhost').pathname);
  if(!name||name==='index.html'){res.writeHead(200,{'Content-Type':'text/html'}).end(html);return}
  if(!/^[a-zA-Z0-9._-]+$/.test(name)){res.writeHead(403).end();return}
  const file=path.join(assets,name);let fd;
  try{fd=fs.openSync(file,'r')}catch{res.writeHead(404).end();return}
  const magic=Buffer.alloc(2);fs.readSync(fd,magic,0,2,0);fs.closeSync(fd);
  const headers={'Content-Type':name.endsWith('.geojson')?'application/geo+json':'application/json','Cache-Control':'no-store'};
  if(magic[0]===31&&magic[1]===139)headers['Content-Encoding']='gzip';
  res.writeHead(200,headers);fs.createReadStream(file).pipe(res);
});
const percentile=(a,p)=>a.length?[...a].sort((x,y)=>x-y)[Math.min(a.length-1,Math.floor(a.length*p))]:null;
const mean=a=>a.length?a.reduce((x,y)=>x+y,0)/a.length:null;
async function main(){
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));let browser;
  try{
    browser=await webkit.launch({headless:true});
    for(const [width,height] of sizes){
      const context=await browser.newContext({...devices['iPhone 13'],viewport:{width,height},locale:'fr-FR'});
      try{
        const page=await context.newPage();
        const idle=async()=>{
          if(await page.evaluate(()=>typeof window.__wcRenderIdle==='boolean'))
            await page.waitForFunction(()=>window.__wcRenderIdle===true,null,{timeout:120000});
          else await page.waitForTimeout(300);
        };
        await page.goto('http://127.0.0.1:'+server.address().port+'/');
        await page.waitForFunction(()=>document.querySelector('#status')?.textContent.includes('cellules source'),null,{timeout:120000});
        await page.locator('#phase13Toggle').click();
        await page.waitForFunction(()=>document.querySelector('#phase13Metadata')?.textContent.includes('243/243'),null,{timeout:120000});
        for(const scenario of ['mask','rebuilt-cells']){
          await page.evaluate(keys=>{
            for(const input of document.querySelectorAll('[data-phase-layer]')){
              const checked=keys.includes(input.dataset.phaseLayer);
              if(input.checked!==checked){input.checked=checked;input.dispatchEvent(new Event('change',{bubbles:true}))}
            }
          },scenario==='mask'?['mask','cities']:['rebuilt','cells']);
          if(scenario==='rebuilt-cells')await page.waitForFunction(()=>document.querySelector('canvas').dataset.phaseCellCount==='9895',null,{timeout:120000});
          await idle();
          await page.evaluate(()=>{const b=window.__bench;b.sample=true;b.geometries=0,b.vertices=0;window.__wcBenchForce()});
          await idle();
          const sample=await page.evaluate(()=>{const b=window.__bench;b.sample=false;
            return window.__wcRenderStats||{geometries:b.geometries,vertices:b.vertices}});
          for(const gesture of gestures){
            const result=await page.evaluate(async({count,gesture})=>{
              const c=document.querySelector('canvas'),b=window.__bench,r=c.getBoundingClientRect();
              Object.assign(b,{armed:true,times:[],bitmap:0,full:0});
              const intervals=[],dispatch=[];let last=performance.now();
              const send=(type,x,y)=>c.dispatchEvent(new PointerEvent(type,{pointerId:1,pointerType:'touch',clientX:r.left+x,clientY:r.top+y,bubbles:true}));
              const x=r.width*.45,y=r.height*.55;
              if(gesture==='pan')send('pointerdown',x,y);
              for(let i=0;i<count;i++){
                await new Promise(resolve=>requestAnimationFrame(resolve));
                const now=performance.now();intervals.push(now-last);last=now;
                const t=performance.now();
                if(gesture==='pan')send('pointermove',x+Math.sin(i/9)*24,y+Math.sin(i/11)*16);
                else c.dispatchEvent(new WheelEvent('wheel',{deltaY:Math.floor(i/6)%2?-1:1,clientX:r.left+x,clientY:r.top+y,bubbles:true,cancelable:true}));
                dispatch.push(performance.now()-t);
              }
              if(gesture==='pan')send('pointerup',x,y);
              await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
              b.armed=false;return {times:b.times,bitmap:b.bitmap,full:b.full,intervals,dispatch,heapBytes:performance.memory?.usedJSHeapSize??null};
            },{count:frames,gesture});
            const total=result.intervals.reduce((a,b)=>a+b,0);
            console.log(JSON.stringify({viewport:[width,height],scenario,gesture,frames,observedFps:1000*frames/total,
              frameP95Ms:percentile(result.intervals,.95),renderJsMeanMs:mean(result.times),renderJsP95Ms:percentile(result.times,.95),
              dispatchMeanMs:mean(result.dispatch),fullRenders:result.full,bitmapRenders:result.bitmap,
              fullViewGeometries:sample.geometries,fullViewVertices:sample.vertices,heapBytes:result.heapBytes}));
            await idle();
          }
        }
      }finally{await context.close()}
    }
  }finally{if(browser)await browser.close();await new Promise(resolve=>server.close(resolve))}
}
main().catch(e=>{console.error(e);process.exitCode=1});
