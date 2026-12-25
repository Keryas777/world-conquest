// WebKit mobile emulation. Physical iPhone performance requires a separate check.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const http=require('node:http');
const {webkit,devices}=require('playwright');

async function run({root=path.resolve('data/generated/global-frontier-preview'),cloudflareAssets=null,viewer=null}={}){
  const assetRoot=cloudflareAssets&&fs.existsSync(path.join(cloudflareAssets,'index.html'))?cloudflareAssets:root;
  const html=fs.readFileSync(viewer||path.join(root,'index.html'),'utf8');
  const server=http.createServer((req,res)=>{
    const name=path.basename(new URL(req.url,'http://localhost').pathname);
    if(!name||name==='index.html'){res.writeHead(200,{'Content-Type':'text/html'}).end(html);return}
    if(!/^[a-zA-Z0-9._-]+$/.test(name)){res.writeHead(403).end();return}
    const file=path.join(assetRoot,name);let fd;
    try{fd=fs.openSync(file,'r')}catch{res.writeHead(404).end();return}
    const magic=Buffer.alloc(2);fs.readSync(fd,magic,0,2,0);fs.closeSync(fd);
    const headers={'Content-Type':name.endsWith('.geojson')?'application/geo+json':'application/json','Cache-Control':'private, no-store'};
    if(magic[0]===31&&magic[1]===139)headers['Content-Encoding']='gzip';
    res.writeHead(200,headers);fs.createReadStream(file).pipe(res);
  });
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
  let browser;
  try{
    browser=await webkit.launch({headless:true});
    for(const [width,height] of [[320,568],[375,667],[390,844],[430,932],[844,390]]){
      const context=await browser.newContext({...devices['iPhone 13'],viewport:{width,height},locale:'fr-FR'});
      const page=await context.newPage(),errors=[],requests=[];
      page.on('request',r=>requests.push(r.url()));
      page.on('pageerror',e=>errors.push(e.message));
      const waitIdle=()=>page.waitForFunction(()=>window.__wcRenderIdle===true,null,{timeout:120000});
      const view=async()=>{await page.waitForFunction(()=>!!document.querySelector('canvas').dataset.view);return page.locator('canvas').getAttribute('data-view')};
      const noOverflow=async()=>assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth&&document.body.scrollWidth<=innerWidth),'No horizontal overflow');
      try{
        await page.goto(`http://127.0.0.1:${server.address().port}/`);
        await page.waitForFunction(()=>document.querySelector('#status').textContent.includes('cellules source'),null,{timeout:120000});
        await waitIdle();await noOverflow();
        assert.equal(requests.some(url=>/global-frontier-inspection-/.test(url)),false,'Diagnostics load lazily');
        for(const id of ['phase13Toggle','quickCompare','mapOnly','plus','minus','fit']){
          const box=await page.locator('#'+id).boundingBox();assert.ok(box&&box.x>=0&&box.x+box.width<=width+1,`${id} visible at ${width}`);
        }
        await page.locator('#phase13Toggle').click();
        await page.waitForFunction(()=>document.querySelector('#phase13Metadata').textContent.includes('243/243'),null,{timeout:120000});
        assert.equal(await page.locator('#phase13Metadata').isVisible(),false,'Technical metadata collapsed');
        assert.equal(requests.some(url=>/experimental-voronoi-graph/.test(url)),false,'Rebuilt graph remains lazy');
        if(width===320){
          const manual=page.locator('details').filter({has:page.locator('#phaseCompare')}).first();
          await manual.locator('summary').first().click();
          const layers=['published','sourceCells','baseline','mask','rebuilt','cells','cities','allCities','coast','borders','adjacency','overlap','holes','components','invalid','gained','lost','cellCoverageGained','cellCoverageLost','cellTerritoryGained','cellTerritoryLost'];
          for(const layer of layers)assert.equal(await page.locator('[data-phase-layer="'+layer+'"]').count(),1,'Manual layer '+layer);
          for(const mode of ['before','overlay','difference','after'])await page.locator('#phaseCompare').selectOption(mode);
          await manual.locator('summary').first().click();
          await page.locator('#diagnosticDetails > summary').click();
          await page.locator('#phaseSearch').fill('2232593');await page.locator('#phaseSearch').press('Enter');
          await page.waitForFunction(()=>document.querySelector('#phase13Result').textContent.includes('GeoNames 2232593'));
          await page.locator('#phaseSearch').fill('400747');await page.locator('#phaseSearch').press('Enter');
          await page.waitForFunction(()=>document.querySelector('#phase13Result').textContent.includes('territoryCode AE → IR'));
          await page.locator('#phaseSearch').fill('AE');await page.locator('#phaseSearch').press('Enter');
          await page.waitForFunction(()=>document.querySelector('#phase13Result').textContent.includes('Masque AE'));
          await page.locator('#phaseCategory').selectOption('cell-coverage-gained');
          assert.ok(await page.locator('#phaseAnomaly option').count()>1);
          await page.locator('#phaseCategory').selectOption('cell-coverage-lost');
          assert.ok(await page.locator('#phaseAnomaly option').count()>1);
          await page.locator('#phaseCategory').selectOption('');
          await page.locator('#diagnosticDetails > summary').click();
        }
        await page.locator('[data-preset="anomalies"]').click();
        await waitIdle();
        assert.equal(await page.locator('[data-phase-layer="mask"]').isChecked(),true,'Anomalies retain territorial context');
        assert.match(await page.locator('#mapMode').textContent(),/Anomalies géographiques/);
        await page.locator('#diagnosticDetails > summary').click();
        await page.locator('#phaseCategory').selectOption('city-outside-mask');
        assert.equal(await page.locator('#phaseCategory').inputValue(),'city-outside-mask','Category survives refresh');
        assert.equal(await page.locator('#phaseAnomaly option').count(),747,'Only the 373 before and 373 after city records are listed');
        const beforeAnomaly=await view();
        await page.locator('#phaseAnomaly').selectOption({index:1});
        await waitIdle();
        const anomalyView=await view(),anomalyValue=await page.locator('#phaseAnomaly').inputValue();
        assert.notEqual(anomalyView,beforeAnomaly,'Anomaly selection focuses the map');
        await page.locator('#phase13Close').click();
        await page.locator('#phase13Toggle').click();
        assert.equal(await view(),anomalyView,'Closing keeps anomaly framing');
        assert.equal(await page.locator('#phaseAnomaly').inputValue(),anomalyValue,'Selection persists');
        await page.locator('#phase13Close').click();
        await page.locator('#quickCompare').click();await waitIdle();
        assert.equal(await view(),anomalyView,'Comparison keeps anomaly framing');
        assert.equal(await page.locator('[data-phase-layer="baseline"]').isChecked(),true);
        await page.locator('#quickCompare').click();await waitIdle();
        assert.equal(await page.locator('[data-phase-layer="mask"]').isChecked(),true);
        await page.locator('#phase13Toggle').click();
        assert.equal(await page.locator('#phaseAnomaly').inputValue(),anomalyValue);
        await page.locator('#phaseCategory').selectOption('');
        await page.locator('#diagnosticDetails > summary').click();
        await page.locator('[data-preset="rebuiltCells"]').click();
        await page.waitForFunction(()=>document.querySelector('canvas').dataset.phaseCellCount==='9895',null,{timeout:120000});
        await waitIdle();
        assert.equal(await page.locator('[data-phase-layer="rebuilt"]').isChecked(),true);
        assert.equal(await page.locator('[data-phase-layer="cells"]').isChecked(),true);
        assert.match(await page.locator('#mapMode').textContent(),/Reconstruction B.*cellules régénérées/);
        await page.locator('#phase13Close').click();
        assert.equal(await page.locator('#phase13Panel').isVisible(),false);
        assert.equal(await page.locator('[data-phase-layer="cells"]').isChecked(),true);
        const canvas=page.locator('canvas');
        await page.locator('#plus').click();await page.locator('#plus').click();await waitIdle();
        const before=await view();
        await page.locator('#phase13Toggle').click();
        assert.equal(await view(),before,'Opening preserves center and zoom');
        await page.locator('[data-preset="before"]').click();await waitIdle();
        assert.equal(await view(),before,'Before preset preserves view');
        await page.locator('#quickCompare').click();await waitIdle();
        assert.equal(await view(),before,'Quick comparison preserves view');
        assert.match(await page.locator('#mapMode').textContent(),/Masques corrigés/);
        await page.locator('#diagnosticDetails > summary').click();
        await page.locator('#phaseSeverity').selectOption('high');
        await page.locator('#phaseCategory').selectOption('city-outside-mask');
        if(await page.locator('#phaseAnomaly option').count()>1)await page.locator('#phaseAnomaly').selectOption({index:1});
        await page.locator('[data-phase-shortcut="douala"]').click();
        await waitIdle();const selectedView=await view();
        const category=await page.locator('#phaseCategory').inputValue(),severity=await page.locator('#phaseSeverity').inputValue(),anomaly=await page.locator('#phaseAnomaly').inputValue();
        await page.locator('#phase13Close').click();
        await page.locator('#phase13Toggle').click();
        assert.equal(await view(),selectedView);
        assert.equal(await page.locator('#phaseCategory').inputValue(),category);
        assert.equal(await page.locator('#phaseSeverity').inputValue(),severity);
        assert.equal(await page.locator('#phaseAnomaly').inputValue(),anomaly);
        if(!(await page.locator('#phaseAnomaly').isVisible()))await page.locator('#diagnosticDetails > summary').click();
        assert.ok(await page.locator('#phaseAnomaly').isVisible());
        await page.locator('#phase13Close').click();
        await page.locator('#mapOnly').click();
        assert.equal(await page.locator('.top').isVisible(),false);
        await page.locator('#mapOnlyExit').click();assert.equal(await view(),selectedView);
        await page.locator('#phase13Toggle').click();
        await page.locator('[data-preset="original"]').click();await waitIdle();
        await page.locator('#phase13Close').click();await page.locator('#fit').click();await waitIdle();
        const world=await view();
        await canvas.evaluate(el=>{
          const r=el.getBoundingClientRect();
          const send=(type,id,x,y)=>el.dispatchEvent(new PointerEvent(type,{pointerId:id,pointerType:'touch',clientX:r.left+x,clientY:r.top+y,bubbles:true}));
          send('pointerdown',1,100,180);send('pointermove',1,120,190);send('pointerup',1,120,190);
          send('pointerdown',2,100,200);send('pointerdown',3,180,200);send('pointermove',3,230,200);
          send('pointerup',2,100,200);send('pointerup',3,230,200);
        });
        await waitIdle();
        assert.equal(await canvas.getAttribute('data-last-gesture'),'pinch');
        assert.ok(Number(await canvas.getAttribute('data-pan-count'))>0);
        assert.notEqual(await view(),world,'Touch gestures change the view');
        for(let i=0;i<8;i++)await page.locator('#plus').click();
        await waitIdle();
        assert.ok(await page.evaluate(()=>window.__wcRenderStats.geometries)<9895,'Zoom culls off-screen geometry');
        await noOverflow();assert.deepEqual(errors,[]);
        console.log(`WebKit mobile ${width}x${height}: presets, persistence, diagnostics, fullscreen, touch and culling passed`);
      }finally{await context.close()}
    }
  }finally{if(browser)await browser.close();await new Promise(resolve=>server.close(resolve))}
}
module.exports={run};
if(require.main===module)run({root:process.env.WC_ASSETS?path.resolve(process.env.WC_ASSETS):undefined,
  viewer:process.env.WC_VIEWER}).catch(e=>{console.error(e);process.exitCode=1});
