// Local production-build UI smoke test. Fixture APIs only; never contacts production or a broker.
// Usage: node scripts/swing-scanner-smoke.cjs <screenshot-directory>
// Requires Playwright on NODE_PATH and an installed Chrome (or PLAYWRIGHT_CHROMIUM_EXECUTABLE).
const assert = require('node:assert/strict');
const http = require('node:http');
const fs = require('node:fs/promises');
const path = require('node:path');
const {chromium} = require('playwright');
const root = path.resolve(__dirname, '../dist/trading-system-web/browser');
const output = path.resolve(process.argv[2]);
const scannerCalls = [];
let fail = false;
const result = market => ({market,checkedAt:'2026-11-29T06:30:00Z',asOf:'2026-11-27',status:'PendingReview',setup:'PullbackContinuation',underlyingInvalidation:60000,universeCount:30,evaluatedCount:24,
  notes:['UI test fixtures — not actual market opportunities.','Completed-session prices, not live quotes. Entry reference and depth require review.','Bounded scan: nearest 24 of 30 in-range contracts checked.'],
  rows:[0,1,2].map(i=>({contract:`${market==='SENSEX'?'BSE':'NSE'}_FO|fixture-${i}`,right:'CE',strike:(market==='BANKNIFTY'?61000:market==='SENSEX'?83000:26000)+i*100,expiry:'2026-12-29',lotSize:30,entryReference:500-i*40,indicativeStop:(500-i*40)*.7,indicativeTarget:(500-i*40)*2,capitalPerLot:(500-i*40)*30,status:'Pending review',entryPlan:market==='NIFTY'?null:{maximumPendingSessions:3,maximumPremiumRise:.02,lastEntryTime:'15:00:00',preserveDecisionStop:market==='BANKNIFTY'}}))});
const server = http.createServer(async(req,res)=>{
  try {
    const url = new URL(req.url,'http://localhost');
    if(url.pathname.startsWith('/api/') || url.pathname.startsWith('/hubs/')) {
      res.setHeader('Content-Type','application/json');
      if(url.pathname==='/api/system/status') return res.end(JSON.stringify({mode:'Paper',liveTradingAvailable:false,tradingEnabled:false,status:'Healthy',observedAtUtc:'2026-11-29T06:30:00Z'}));
      if(url.pathname==='/api/auth/me') return res.end(JSON.stringify({username:'ui-test',roles:['Administrator']}));
      if(url.pathname.startsWith('/api/research/swing-automation/')) {
        assert.equal(req.method,'GET');const market=url.pathname.split('/').at(-1);scannerCalls.push(market);
        if(fail){res.writeHead(503);return res.end('{}');}
        return res.end(JSON.stringify({state:{market,status:'Holding',detail:'Fixture: automatically monitoring stop and target.',checkedAt:new Date().toISOString(),scan:result(market),pending:null},
          positions:[{id:'fixture',contract:market+' DEC CE',status:'Active',quantity:60,entry:500,current:550,stop:350,target:1000,netPnl:2800,costs:200,entered:'2026-11-27T04:00:00Z',exited:null,liveStatus:'Protected',liveBroker:'Groww',liveError:null}]}));
      }
      res.writeHead(503);return res.end('{}');
    }
    const file = path.join(root,path.extname(url.pathname)?decodeURIComponent(url.pathname):'index.html');
    assert.ok(path.resolve(file).startsWith(root+path.sep));
    res.setHeader('Content-Type',file.endsWith('.js')?'text/javascript':file.endsWith('.css')?'text/css':file.endsWith('.html')?'text/html':'application/octet-stream');
    res.end(await fs.readFile(file));
  } catch {res.writeHead(500);res.end();}
});
(async()=>{
  let browser;
  try {
    await fs.mkdir(output,{recursive:true});
    await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
    const origin=`http://127.0.0.1:${server.address().port}`;
    browser=await chromium.launch({headless:true,executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE||'C:/Program Files/Google/Chrome/Application/chrome.exe'});
    const page=await browser.newPage({viewport:{width:1440,height:900}});
    const errors=[];page.on('pageerror',e=>errors.push(e.message));
    await page.route('**/*',route=>new URL(route.request().url()).origin===origin?route.continue():route.abort());
    await page.goto(origin+'/nifty');
    const mainTabs=page.locator('.market-tab-group > button');
    assert.equal(await mainTabs.count(),4);
    assert.equal((await mainTabs.nth(2).locator('.market-name').textContent()).trim(),'Sensex');
    assert.equal((await mainTabs.nth(3).textContent()).trim(),'Swing Scanner');
    await page.screenshot({path:path.join(output,'navigation.png'),fullPage:true});
    await mainTabs.nth(3).click();
    const screen=page.getByRole('dialog',{name:'Swing Scanner'});
    await screen.getByText('Paper net P&L',{exact:true}).waitFor();
    await screen.getByText('Discovery candidates and completed-session basis',{exact:true}).click();
    await screen.getByText('61000CE',{exact:true}).waitFor();
    assert.ok((await screen.innerText()).includes('27 Nov 2026'));
    assert.ok((await screen.innerText()).includes('29 Dec 2026'));
    assert.equal(await screen.locator('table').count(),2);
    await page.screenshot({path:path.join(output,'desktop.png')});
    await screen.getByText('Entry plan & contract details',{exact:true}).first().click();
    await screen.getByText('Bank Nifty preserves the original decision-stop floor.',{exact:false}).first().waitFor();
    const nav=screen.getByRole('navigation',{name:'Scanner market'});
    await nav.getByRole('button',{name:'Nifty',exact:true}).click();await screen.getByText('Discovery candidates and completed-session basis',{exact:true}).click();await screen.getByText('26000CE',{exact:true}).waitFor();
    await nav.getByRole('button',{name:'Sensex',exact:true}).click();await screen.getByText('Discovery candidates and completed-session basis',{exact:true}).click();await screen.getByText('83000CE',{exact:true}).waitFor();
    fail=true;await screen.getByRole('button',{name:'Refresh status'}).click();await screen.getByRole('alert').waitFor();assert.equal(await screen.locator('table').count(),0);
    fail=false;await screen.getByRole('button',{name:'Refresh status'}).click();await screen.getByText('Paper net P&L',{exact:true}).waitFor();
    await screen.getByText('Discovery candidates and completed-session basis',{exact:true}).click();await screen.getByText('83000CE',{exact:true}).waitFor();
    await page.setViewportSize({width:390,height:844});await page.screenshot({path:path.join(output,'mobile.png')});
    assert.ok(await screen.evaluate(el=>el.scrollWidth<=el.clientWidth+1));
    await page.keyboard.press('Escape');await screen.waitFor({state:'detached'});assert.equal(await screen.count(),0);
    const mobileTab=page.locator('.swing-scanner-tab');
    const tabBounds=await mobileTab.boundingBox();
    assert.ok(tabBounds && tabBounds.x>=0 && tabBounds.x+tabBounds.width<=390);
    await page.screenshot({path:path.join(output,'navigation-mobile.png')});
    await mobileTab.click();await screen.waitFor();
    await page.keyboard.press('Escape');await screen.waitFor({state:'detached'});
    assert.ok(['BANKNIFTY','NIFTY','SENSEX'].every(m=>scannerCalls.includes(m)));
    assert.deepEqual(errors,[]);
    console.log(JSON.stringify({passed:true,checks:['fourth main tab opens scanner after Sensex','desktop rows and dates','entry details','three market switches','error/retry','mobile overflow','Escape close','no page errors'],scannerCalls,output}));
  } finally {await browser?.close();await new Promise(resolve=>server.close(resolve));}
})().catch(e=>{console.error(e);process.exitCode=1;});
