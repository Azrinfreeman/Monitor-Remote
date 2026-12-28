import {spawn} from 'node:child_process';
import assert from 'node:assert/strict';
import {mkdtempSync, rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {once} from 'node:events';
const powerRoot=mkdtempSync(join(tmpdir(),'MonitorRemote-Smoke-'));
const server=spawn('dotnet',['bin/Debug/net10.0/MonitorRemote.dll'],{env:{...process.env,MONITOR_PORT:'18765',MONITOR_DEMO:'1',MONITOR_PC_POWER_FILE:join(powerRoot,'pc-power.json'),MONITOR_MUTE_MARKER:join(powerRoot,'mute-marker.txt'),MONITOR_BLANK_MARKER:join(powerRoot,'blank-marker.json')},stdio:['ignore','pipe','pipe']});
let logs='';server.stdout.on('data',d=>logs+=d);server.stderr.on('data',d=>logs+=d);
const base='http://127.0.0.1:18765';
async function request(path,data,cookie,origin=base){return fetch(base+path,{method:data===undefined?'GET':'POST',headers:{...(data===undefined?{}:{'Content-Type':'application/json','X-Monitor-Request':'1',Origin:origin}),...(cookie?{Cookie:cookie}:{})},body:data===undefined?undefined:JSON.stringify(data)});}
try{
  let ready=false;for(let i=0;i<100;i++){try{if((await fetch(base)).ok){ready=true;break;}}catch{}await new Promise(r=>setTimeout(r,100));}assert(ready,logs);
  assert.equal((await request('/api/monitors')).status,401);
  const code=logs.match(/Pairing code: (\d{6})/)[1];
  assert.equal((await request('/api/pair',{code},undefined,'http://evil.example')).status,403);
  assert.equal((await request('/api/pair',{code:'wrong'})).status,401);
  const paired=await request('/api/pair',{code});assert.equal(paired.status,200);
  const setCookie=paired.headers.get('set-cookie');
  assert.match(setCookie,/HttpOnly/i);
  assert.match(setCookie,/SameSite=Strict/i);
  assert.match(setCookie,/Path=\//i);
  assert.doesNotMatch(setCookie,/Max-Age=/i,'persistent cookie must have no finite Max-Age');
  assert.doesNotMatch(setCookie,/Expires=/i,'persistent cookie must have no fixed Expires');
  const pairBody=await paired.json();assert.equal(pairBody.sessionPolicy,'persistent');
  const cookie=setCookie.split(';')[0];
  const statusInfo=await (await request('/api/status',undefined,cookie)).json();assert.equal(statusInfo.sessionPolicy,'persistent');
  const missingHeader=await fetch(base+'/api/logout',{method:'POST',headers:{'Content-Type':'application/json',Origin:base,Cookie:cookie},body:'{}'});
  assert.equal(missingHeader.status,403,'missing X-Monitor-Request header rejected');
  const oversized=await request('/api/displays/power',{state:'wake',pad:'x'.repeat(70000)},cookie);
  assert.equal(oversized.status,413,'oversized payload rejected');
  assert.equal((await (await request('/api/monitors',undefined,cookie)).json())[0].name,'Demo monitor');
  assert.equal((await request('/api/monitors/0/brightness',{value:101},cookie)).status,400);
  const brightness=await request('/api/monitors/0/brightness',{value:25},cookie);
  assert.equal(brightness.status,200);
  assert.deepEqual(await brightness.json(),{requested:25,confirmed:false,brightness:null,simulated:true});
  assert.equal((await request('/api/displays/power',{state:'invalid'},cookie)).status,400);
  for(const state of ['off','wake','redetect','awake']){
    const path=state==='awake'?'/api/pc-power/awake':'/api/displays/power';
    const power=await request(path,state==='awake'?{}:{state},cookie);assert.equal(power.status,200);
    assert.deepEqual(await power.json(),{requested:true,confirmed:false,simulated:true});
  }
  const blank=await request('/api/displays/power',{state:'blank',dimBrightness:true},cookie);assert.equal(blank.status,200);
  const blankJson=await blank.json();assert.equal(blankJson.blanked,true);assert.equal(blankJson.simulated,true);
  const statusBlank=await (await request('/api/status',undefined,cookie)).json();assert.equal(statusBlank.displayBlanked,true);
  const unblank=await request('/api/displays/power',{state:'unblank'},cookie);assert.equal(unblank.status,200);
  assert.equal((await unblank.json()).blanked,false);
  const wolUnauth=await request('/api/pc-power/wol');assert.equal(wolUnauth.status,401);
  const wol=await (await request('/api/pc-power/wol',undefined,cookie)).json();
  assert.equal(wol.simulated,true);assert.equal(wol.primary.mac,'02:00:00:00:00:01');assert.equal(wol.primary.port,9);
  assert.equal((await request('/api/logout',{},cookie)).status,200);
  assert.equal((await request('/api/monitors',undefined,cookie)).status,401);
  // Throttle kicks in after 10 LAN pairing attempts per 10-minute window.
  let throttled=false;
  for(let i=0;i<15;i++){const attempt=await request('/api/pair',{code:'000000'});if(attempt.status===429){throttled=true;break;}}
  assert.equal(throttled,true,'pairing throttle rejects excessive attempts with 429');
  console.log('PASS: UI, pairing, persistent cookie, authorization, origin/CSRF protection, payload limits, throttle, validation, demo worker and logout');
}finally{const exited=once(server,'exit');server.kill();await exited;rmSync(powerRoot,{recursive:true,force:true});}
