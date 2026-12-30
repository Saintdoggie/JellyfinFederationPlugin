'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { JSDOM } = require('jsdom');
const script = fs.readFileSync(require('node:path').join(__dirname, '../client/federation-adaptive.js'), 'utf8');

function copy(id, height, rate, budget, overrides = {}) {
  return {
    Id: id, Name: id, TimelineId: 'same', TimelineName: 'Same cut', RunTimeTicks: 7200e7,
    Width: Math.round(height * 16 / 9), Height: height, Bitrate: rate * 1e6, BudgetMbps: budget,
    ConfiguredCapMbps: null, MaxHeight: 1080, CanConvert: true, AutoEligible: true,
    FallbackEligible: true, OwnerKey: 'owner' + id,
    Streams: [{ Type: 'Audio', Index: 1, Language: 'eng', Title: 'Main' }], ...overrides
  };
}
async function fixture(t) {
  const dom = new JSDOM('<body></body>', { runScripts: 'outside-only', url:'http://localhost/web/', pretendToBeVisual:true });
  const w = dom.window;
  t.after(() => w.close());
  w.MediaSource = function () {};
  w.eval(script);
  const core = w.__federationAdaptiveCore;
  const Player = await w.FederationAdaptivePlayer();
  const player = new Player({ playbackManager:{getMaxStreamingBitrate: () => 40e6} });
  const high = copy('high', 2160, 100, 12), low = copy('low', 480, 2.2, 8);
  const rows = Object.assign([high, low], { singleUpgrade: true });
  const policy = player.policy = { once:true, currentId:low.Id, reference:low, audio:1, subtitle:-1,
    owners:new Map(rows.map(r=>[r.Id,r.OwnerKey])), rejected:{} };
  player.healthySince = Date.now()-5000;
  player.active = {video:{currentTime:5, paused:false, seeking:false, playbackRate:1, videoHeight:480, videoWidth:854},
    offset:0, confirmed:5, session:'first'};
  player.sources = async () => rows;
  return { w, player, policy, high, low, rows, core };
}

test('a narrow original uses a smaller start and one capped owner upgrade', async t => {
  const {core, policy, high, low, rows} = await fixture(t);
  const original = {...policy, reference:high, currentId:high.Id};
  assert.equal(core.starter(original, rows, 40e6).row, low);
  assert.equal(core.starter(policy, rows, 40e6), null);
  const next = core.nextOffer(policy, rows, 40e6, false);
  assert.equal(next.row, high);
  assert.equal(next.needsOwner, true);
  assert.equal(next.ceiling, 12e6);
  assert.equal(next.height, 1080);
  assert.equal(core.nextOffer(policy, rows, 7e6, false).ceiling, 7e6);
  high.ConfiguredCapMbps = 5;
  assert.equal(core.nextOffer(policy, rows, 40e6, false).ceiling, 5e6);
  high.CanConvert = false;
  assert.equal(core.nextOffer(policy, rows, 40e6, false), null);
});

test('no automatic change for pinned versions or uncertain timelines, tracks, image or owner', async t => {
  const {core,policy,high,low} = await fixture(t);
  for (const patch of [{AutoEligible:false},{OwnerKey:low.OwnerKey},{TimelineId:''},{TimelineName:'Longer cut'},
    {RunTimeTicks:high.RunTimeTicks + 3e6},{Height:0},{Width:0},{BudgetMbps:0},{BudgetMbps:2},{MaxHeight:480},
    {Streams:[{Type:'Audio',Index:1,Title:'Commentary',Language:'eng'}]},{Streams:[...low.Streams,...low.Streams]}]) {
    assert.equal(core.nextOffer(policy, [low,{...high,...patch}],40e6,false),null,JSON.stringify(patch));
  }
  assert.equal(core.nextOffer({...policy,pinned:true},[low,high],40e6,false),null);
  assert.equal(core.starter({...policy,pinned:true,reference:high,currentId:high.Id},[low,high],40e6),null);
  assert.equal(core.starter({...policy,reference:{...high,Bitrate:9e6,MaxHeight:0},currentId:high.Id},[low,high],40e6),null);
});

test('a real decoded improvement and a continuous, growing reserve are both required', async t => {
  const {core,player} = await fixture(t);
  const video={videoHeight:1080,videoWidth:1920,readyState:4,seeking:false,
    buffered:{length:1,start:()=>11,end:()=>23}};
  const ready=(elapsed,at)=>core.upgradeReady({video},player.active,elapsed,at,11);
  assert.equal(ready(7,12),true);
  assert.equal(ready(11,12),false,'too slow');
  assert.equal(ready(7,10),false,'gap at playhead');
  assert.equal(ready(8,14),false,'insufficient reserve');
  video.videoHeight=480; video.videoWidth=854;
  assert.equal(ready(7,12),false,'owner returned the same quality');
});

test('a failed trial does not retry or drift between servers even after long playback', async t => {
  const {player,policy,rows} = await fixture(t);
  let attempts=0;
  player.prepare=async()=>{ attempts++; };
  await Promise.all([player.evaluate(),player.evaluate()]);
  rows.reverse();
  policy.lastSwitch=0;
  await player.evaluate();
  assert.equal(attempts,1);
  assert.equal(policy.currentId,'low');
});

test('one emergency retreat to the original starter stays locked even when the better owner returns', async t => {
  const {player,policy,rows,high,low} = await fixture(t);
  Object.assign(policy,{currentId:high.Id,reference:high,tried:true,upgraded:true,delivered:12e6});
  player.active.error=true;
  player.sources=async()=>Object.assign([{...low,AutoEligible:false}],{singleUpgrade:true});
  const changes=[];
  player.prepare=async(next,failed)=>{ changes.push([next.Id,failed]); };
  await player.evaluate();
  player.sources=async()=>rows;
  await player.evaluate();
  player.active.error=false;
  await player.evaluate();
  assert.deepEqual(changes, [['low',true]]);
});

test('the second request is bound to the chosen file, matched tracks, height and uplink budget', async t => {
  const {player,w,core,high} = await fixture(t);
  player.api={getUrl:x=>x,getCurrentUserId:()=> 'viewer',accessToken:()=> 'token',deviceId:()=> 'device'};
  player.item={Id:'film'};
  let sent;
  w.fetch=async (url,opts)=>{
    sent=JSON.parse(opts.body);
    return Response.json({MediaSources:[{Id:high.Id,TranscodingUrl:'/master.m3u8'}]});
  };
  await player.playbackInfo(high.Id,11,5,7,new AbortController().signal,core.oneOffer(high,40e6));
  assert.equal(sent.MediaSourceId,high.Id);
  assert.equal(sent.StartTimeTicks,11e7);
  assert.equal(sent.AudioStreamIndex,5);
  assert.equal(sent.SubtitleStreamIndex,7);
  assert.equal(sent.AllowVideoStreamCopy,false);
  assert.equal(sent.MaxStreamingBitrate,12e6);
  assert.equal(sent.DeviceProfile.MaxStreamingBitrate,12e6);
  assert.equal(sent.DeviceProfile.CodecProfiles[0].Conditions[0].Value,'1080');
});

test('a one-play preset keeps its manual selector through the adaptive profile lookup', async t => {
  const {player,policy,low,rows} = await fixture(t);
  const item = { Id:'title', Type:'Movie', ProviderIds:{FederationKey:'key'}, ServerId:'server' };
  const lookup = { mediaSourceId:low.Id, federationVersionLookup:true };
  assert.ok(player.canPlayItem(item,lookup));
  assert.equal(lookup.mediaSourceId,low.Id);
  const media = {Id:low.Id,TranscodingUrl:'/master.m3u8',DefaultAudioStreamIndex:1};
  item.PresetMediaSource=media;
  player.deps.ServerConnections={getApiClient:()=>({getCurrentUserId:()=> 'viewer',serverAddress:()=> 'http://localhost'})};
  player.sources=async()=>rows;
  player.playbackInfo=async()=>assert.fail('Manual selection must not be negotiated twice');
  player.openSource=async()=>({video:{style:{},play:async()=>{},volume:1},source:media});
  player.bind=player.refreshTrackControls=()=>{};
  await player.startPlayback({item,mediaSource:media,url:media.TranscodingUrl},player.revision);
  assert.equal(player.policy.pinned,true);
  assert.equal(player.policy.currentId,low.Id);
  assert.equal(player.modeToggle.disabled,true);
  assert.equal(player.timer,null);
  assert.notEqual(policy,player.policy);
});

test('fresh owner permission, budget and the actual negotiated tracks are rechecked before the swap', async t => {
  for (const change of ['revoked','cap','language','index','disabled','origin','session','off']) {
    const {w,player,policy,high,rows,core} = await fixture(t);
    const original = player.active;
    const candidate = {video:{videoHeight:1080,videoWidth:1920,readyState:4,currentTime:5,playbackRate:1,seeking:false,
      buffered:{length:1,start:()=>0,end:()=>48},play:async()=>{}},offset:0,session:'new'};
    const source = {Id:high.Id,TranscodingUrl:'/master.m3u8',RunTimeTicks:high.RunTimeTicks,
      DefaultAudioStreamIndex:change==='index'?4:1,MediaStreams:change==='language'?[{...high.Streams[0],Language:'spa'}]:high.Streams};
    const closed = [], released = [];
    player.api={getUrl:x=>'http://localhost/'+x,serverAddress:()=> 'http://localhost',deviceId:()=> 'device',accessToken:()=> 'fixture'};
    player.request=async()=>({Lease:'one'});
    player.playbackInfo=async()=>({PlaySessionId:change==='session'?original.session:'new',MediaSources:[source]});
    player.openSource=async()=>candidate;
    player.disposeSource=e=>closed.push(e.session);
    player.stopEncoding=id=>closed.push(id);
    player.sources=async()=>{
      const copy={...high};
      if(change==='cap')copy.BudgetMbps=5;
      if(change==='origin')copy.OwnerKey='other';
      if(change==='disabled')copy.CanConvert=false;
      return Object.assign(change==='revoked'?[rows[1]]:[copy,rows[1]],{singleUpgrade:change!=='off'});
    };
    w.fetch=async(url,options)=> {if(options.method==='DELETE')released.push(url);return new Response();};
    await player.prepare(high,false,core.oneOffer(high,40e6));
    assert.equal(player.active,original,change);
    assert.equal(policy.currentId,'low');
    assert.equal(player.preparing,null);
    assert.ok(!closed.includes('first'));
    assert.equal(released.length,1);
    if(!['session','index','language'].includes(change)) assert.deepEqual(closed,['new']);
  }
});

test('an active seek or cancellation interrupts a stalled decoder without spending the promotion', async t => {
  const {w,player,policy,high,core} = await fixture(t);
  const current = player.active;
  const source = {Id:high.Id,TranscodingUrl:'/master.m3u8',RunTimeTicks:high.RunTimeTicks,MediaStreams:high.Streams};
  player.api={getUrl:x=>'http://localhost/'+x,serverAddress:()=> 'http://localhost',deviceId:()=> 'device',accessToken:()=> 'fixture'};
  player.request=async()=>({Lease:'one'});
  player.playbackInfo=async()=>({PlaySessionId:'next',MediaSources:[source]});
  const retired=[];
  player.disposeSource=e=>retired.push(e.session);
  w.fetch=async()=>new Response();
  player.openSource=async()=>({offset:0,session:'next',video:{videoWidth:1920,videoHeight:1080,
    readyState:4,buffered:{length:1,start:()=>0,end:()=>48},play:()=>{
      player.cancelPreparation();
      return new Promise(()=>{});
    }}});
  policy.tried=true;
  await player.prepare(high,false,core.oneOffer(high,40e6));
  assert.equal(player.active,current);
  assert.deepEqual(retired,['next']);
  assert.equal(policy.tried,false);
});

test('only a new quality trial uses spare capacity and a matching picture size', async t => {
  const {core, policy, high, low, rows} = await fixture(t);
  high.MaxHeight = 0;
  high.BudgetMbps = 40;
  const current = {...policy,reference:high,currentId:high.Id};
  for (const [spare, height] of [[35,2160],[34,1080],[12,1080],[8,1080],[7,720],[4,720],[3,480],[1,360]]) {
    high.TrialHeadroomMbps=spare;
    const trial=core.trialOffer(high,40e6);
    assert.equal(trial.ceiling,spare*1e6);
    assert.equal(trial.height,height);
    assert.equal(trial.trial,true);
    assert.equal(!!core.nextOffer(policy,rows,40e6,false),height>480);
  }
  high.MaxHeight=540;
  high.TrialHeadroomMbps=20;
  assert.equal(core.trialOffer(high,40e6).height,540);
  high.MaxHeight=0;
  assert.equal(core.trialOffer({...high,Bitrate:4e6},5e6).height,2160,'a fitting original does not need resizing');
  for (const spare of [0,-1,NaN,Infinity,'10']) {
    high.TrialHeadroomMbps=spare;
    assert.equal(core.nextOffer(policy,rows,40e6,false),null);
  }
  high.TrialHeadroomMbps=low.TrialHeadroomMbps=0;
  assert.equal(core.starter(current,rows,40e6).row,low);
  assert.equal(core.nextOffer(current,rows,40e6,true).row,low);
  assert.equal(core.oneOffer(high,40e6).ceiling,40e6);
  delete high.TrialHeadroomMbps;
  assert.equal(core.nextOffer(policy,rows,40e6,false).height,2160,'older plugin');
});

test('only the explicit final source check includes a trial session and it stays out of the URL', async t => {
  const {w,player}=await fixture(t);
  const requests=[];
  delete player.sources;
  player.item={Id:'movie'};
  player.api={getUrl:s=>s,deviceId:()=> 'web',accessToken:()=> 'fixture'};
  w.fetch=async (path, options)=>{
    requests.push({path,headers:options.headers});
    return Response.json({Sources:[],SingleUpgrade:true});
  };
  await player.sources();
  await player.sources(null,'trial-session');
  assert.equal(requests[0].headers['X-Federation-Trial-Session'],undefined);
  assert.equal(requests[1].headers['X-Federation-Trial-Session'],'trial-session');
  assert.equal(requests[1].path,requests[0].path);
  assert.ok(!requests[1].path.includes('trial-session'));
});

test('the reserve detector ignores isolated dips, skips and the end of the film', async t => {
  const {core}=await fixture(t);
  const series=(levels,end=90,positions=[])=>{
    const samples=[];
    return levels.map((ahead,i)=>core.draining(samples,positions[i]??i,ahead,end-(positions[i]??i)));
  };
  assert.deepEqual(series([11,10,9,8,7]),[false,false,false,false,true]);
  assert.ok(!series([10,9,8,7,9,8,7,9]).includes(true));
  assert.ok(!series([12,11,10,9,8,7,6],12).includes(true));
  assert.ok(!series([14,13,12,11,6],90,[0,1,2,3,18]).includes(true));
  assert.ok(!series([14,13,12,11,6],90,[20,21,22,23,6]).includes(true));
  assert.ok(!series([15,14,13,12,11,10,9,8]).includes(true));
  const samples=[];
  for(let i=0;i<3000;i++) core.draining(samples, i/10, 12, 600);
  assert.ok(samples.length<=17);
  assert.equal(core.draining(samples,300,NaN,600),false);
  assert.equal(samples.length,0);
});

function promoted(f) {
  const {player,high,policy}=f;
  Object.assign(policy,{currentId:high.Id,reference:high,upgraded:true,tried:true,delivered:12e6});
  const entry=player.active, v=entry.video;
  Object.assign(v,{currentTime:0, videoWidth:1920, videoHeight:1080, buffered:{length:1,start:()=>0,end:()=>11}});
  return entry;
}

test('one precaution when the reserve falls, none on a pause, a manual selection or a seek', async t => {
  const f=await fixture(t);
  const {player,policy}=f,entry=promoted(f),v=entry.video;
  const events=[];
  player.schedule=(immediate,target)=>events.push([immediate,target]);
  for(const event of ['pause','manual','seek','speed','disabled','normal']) {
    entry.reserveSamples=null;
    for (let i=0;i<=5;i++) {
      v.currentTime=i;
      v.paused=event==='pause' && i===2;
      v.seeking=event==='seek' && i===2;
      v.playbackRate=event==='speed' ? 2:1;
      policy.pinned=event==='manual';
      player.enabled=event!=='disabled';
      player.watchReserve(entry);
    }
    assert.equal(events.length,event==='normal'?1:0,event);
  }
  assert.deepEqual(events,[[true,entry]]);
  assert.equal(player.reserveAction(entry),'wait');
  v.currentTime=8;
  assert.equal(player.reserveAction(entry),'take');
  v.buffered.end=()=>30;
  assert.equal(player.reserveAction(entry),'cancel');
  player.sources=async()=>assert.fail('recovered before the check');
  await player.evaluate(entry);
});

test('a refilled stream keeps its picture, releases the backup and can still recover on a real error',async t=>{
  const f=await fixture(t);
  const {w,player,high,policy,low}=f,entry=promoted(f);
  entry.video.currentTime=6;
  entry.confirmed=6;
  const source={Id:low.Id,RunTimeTicks:low.RunTimeTicks,MediaStreams:low.Streams,TranscodingUrl:'/master.m3u8'};
  const released=[],doors=[];
  player.api={getUrl:x=>'http://localhost/'+x,deviceId:()=> 'device',accessToken:()=> 'fixture'};
  player.request=async()=>({Lease:'one'});
  player.playbackInfo=async()=>({PlaySessionId:'reserve',MediaSources:[source]});
  player.openSource=async()=>{
    entry.video.buffered.end=()=>20;
    return {session:'reserve',offset:0,video:{videoHeight:480}};
  };
  player.disposeSource=e=>released.push(e.session);
  w.fetch=async(url,{method})=>{if(method==='DELETE')doors.push(url);return new Response();};
  await player.evaluate(entry);
  assert.equal(player.active,entry);
  assert.deepEqual(released,['reserve']);
  assert.equal(doors.length,1);
  assert.equal(policy.currentId,high.Id);
  assert.equal(policy.rejected[low.Id],undefined);
  assert.ok(!policy.rescued);
  entry.error=true;
  let changes=0;
  player.prepare=async(next,failed)=>{assert.equal(next,low);assert.ok(failed);changes++;};
  await player.evaluate();
  await player.evaluate();
  assert.equal(changes,1);
});

test('the browser Data Saver signal suppresses extra streams without muting failures',async t=>{
  const f=await fixture(t);
  const {player,w,policy}=f;
  Object.defineProperty(w.navigator,'connection',{value:{saveData:true}});
  const attempts=[];
  player.prepare=async(next,failed)=>attempts.push(failed);
  await player.evaluate();
  assert.deepEqual(attempts,[]);
  assert.ok(policy.saving);
  promoted(f).error=true;
  await player.evaluate();
  assert.deepEqual(attempts,[true]);
});

test('Stream info shows live decoder values and status without naming the friend or making a request', async t=>{
  const f=await fixture(t);
  const {player,policy,w}=f,entry=promoted(f);
  entry.limit=12e6;
  entry.video.currentTime=4.25;
  policy.reference.Name='private friend';
  player.sources=async()=>assert.fail('Unexpected poll');
  w.fetch=async()=>assert.fail('Unexpected network traffic');
  player.createSurface();
  player.createInfo();
  assert.equal(player.infoPanel.hidden,true);
  player.infoButton.click();
  assert.equal(player.infoButton.getAttribute('aria-expanded'),'true');
  assert.equal(player.info.picture.textContent,'1080p');
  assert.equal(player.info.reserve.textContent,'6.8 s');
  assert.equal(player.info.cap.textContent,'12 Mbps');
  assert.ok(!player.infoPanel.textContent.includes('private friend'));
  assert.match(player.info.note.textContent,/sharper copy/);
  player.preparing={failed:true};
  player.refreshInfo();
  assert.match(player.info.note.textContent,/lighter/);
  player.surface.dispatchEvent(new w.KeyboardEvent('keydown',{key:'Escape'}));
  assert.equal(player.infoPanel.hidden,true);
  assert.equal(player.infoButton.getAttribute('aria-expanded'),'false');
});

test('a full upload eventually restores the normal buffer without starting another server', async t=>{
  const {player,high,policy}=await fixture(t);
  high.TrialHeadroomMbps=0;
  const config=player.active.hls={config:{maxBufferLength:14,maxBufferSize:32*1024*1024}};
  let started=0;
  player.prepare=async()=>started++;
  for (let i=0;i<3;i++) await player.evaluate();
  assert.equal(started,0);
  assert.equal(policy.tried,true);
  assert.equal(policy.limited,true);
  assert.equal(config.config.maxBufferLength,45);
  assert.equal(config.config.maxBufferSize,128*1024*1024);
});

test('disposing an invisible trial releases exactly its own slot once, never an unrelated stream', async t=>{
  const {player,w}=await fixture(t);
  const released=[];
  w.fetch=async(url,{method})=>{released.push([method,url]);return new Response();};
  const api={getUrl:x=>x,getCurrentUserId:()=> 'viewer',deviceId:()=> 'browser',accessToken:()=> 'fixture'};
  const video={pause(){},load(){},remove(){},removeAttribute(){}};
  const hidden={trial:true,session:'test-session',api,video,viewer:'viewer'};
  player.stopEncoding=()=>{};
  player.disposeSource(hidden);
  player.disposeSource(hidden);
  player.disposeSource({...hidden,trial:false,disposed:false});
  player.disposeSource({...hidden,viewer:'another',disposed:false});
  assert.deepEqual(released,[['DELETE','Plugins/Federation/Adaptive/Trial/test-session']]);
});

test('a lost reservation or changed picture limit cancels even a fully buffered upgrade',async t=>{
  for (const change of [{TrialHeadroomMbps:0},{TrialHeadroomMbps:7},{MaxHeight:720}]) {
    const {player,core,policy,rows,high,w}=await fixture(t);
    const cap=core.nextOffer(policy,rows,40e6,false);
    const source={Id:high.Id,RunTimeTicks:high.RunTimeTicks,MediaStreams:high.Streams,TranscodingUrl:'/master.m3u8'};
    const closed=[];
    player.api={getUrl:x=>'http://localhost/'+x,deviceId:()=> 'device',accessToken:()=> 'fixture'};
    player.request=async()=>({Lease:'one'});
    player.playbackInfo=async()=>({PlaySessionId:'held',MediaSources:[source]});
    player.openSource=async()=>({session:'held',offset:0,video:{videoWidth:1920,videoHeight:1080,readyState:4,
        buffered:{length:1,start:()=>0,end:()=>50},play:async()=>{}}});
    let checked;
    player.sources=async(_signal,session)=>{
      checked=session;
      return Object.assign([{...high,...change},rows[1]],{singleUpgrade:true});
    };
    player.disposeSource=e=>closed.push(e.session);
    w.fetch=async()=>new Response();
    await player.prepare(high,false,cap);
    assert.equal(checked,'held');
    assert.deepEqual(closed,['held']);
    assert.equal(player.active.session,'first');
  }
});

test('the hidden decoder leaves room for the final recheck when the first segment has only just arrived', async t=>{
  const {core,player}=await fixture(t);
  let end=18;
  const candidate={video:{videoWidth:1920,videoHeight:1080,readyState:4,
    buffered:{length:1,start:()=>8,end:()=>end}}};
  assert.equal(core.upgradeReady(candidate,player.active,5,8,8),true);
  assert.equal(core.upgradeReady(candidate,player.active,5,8,8,1),false);
  assert.equal(core.upgradeReady(candidate,player.active,5.2,8.2,8),false);
  end=20;
  assert.equal(core.upgradeReady(candidate,player.active,5.3,8.3,8,1),true);
  assert.equal(core.upgradeReady(candidate,player.active,5.5,8.5,8),true);
});

test('leaving a tab releases its trial once and signing out cannot transfer cleanup to another viewer', async t=>{
  const {player,w}=await fixture(t);
  let calls=0;
  const api={getUrl:x=>x,getCurrentUserId:()=> 'viewer',deviceId:()=> 'browser',accessToken:()=> 'fixture'};
  const entry={trial:true,session:'test-session',api,viewer:'viewer'};
  w.fetch=async(_path,{keepalive,method})=>{assert.ok(keepalive);assert.equal(method,'DELETE');calls++;return new Response()};
  player.releaseTrial({...entry,viewer:'someone-else'});
  player.releaseTrial({...entry,api:{getCurrentUserId:()=>{throw Error('gone');}}});
  assert.equal(calls,0);
  player.releaseTrial(entry);
  player.releaseTrial(entry);
  assert.equal(calls,1);
});

test('canceling an emergency does not spend the next real recovery', async t=>{
  const f=await fixture(t);
  const {player,low,policy,w}=f;
  const current=promoted(f);
  current.video.currentTime=5;
  current.error=true;
  player.api={getUrl:x=>x,deviceId:()=> 'browser',accessToken:()=> 'fixture'};
  w.fetch=async()=>new Response();
  let granted=0;
  player.request=async()=>{
    granted++;
    player.cancelPreparation();
    return {Lease:'one'};
  };
  await player.evaluate();
  assert.equal(granted,1);
  assert.equal(player.active,current);
  assert.ok(!policy.returnAttempted);
  assert.ok(!policy.rescued);
  assert.equal(policy.rejected[low.Id],undefined);
  player.request=async()=>{granted++;throw Error('no capacity');};
  await player.evaluate();
  await player.evaluate();
  assert.equal(granted,2,'one real attempt after cancellation and no further retries on denial');
  assert.equal(policy.returnAttempted,true);
  assert.ok(!policy.rescued);
});

test('a late starter cannot add a second info button or hijack the new movie',async t=>{
  const {player,high,low,w}=await fixture(t);
  player.active=null;
  player.deps.ServerConnections={getApiClient:()=>({getCurrentUserId:()=> 'viewer',serverAddress:()=> 'http://localhost'})};
  player.bind=player.refreshTrackControls=player.schedule=()=>{};
  player.openSource=async media=>({source:media,video:{style:{},play:async()=>{},volume:1}});
  let release,entered;
  const started=new Promise(r=>{entered=r;});
  player.startSmaller=async()=>new Promise(r=>{release=r;entered();});
  const make=(id,row)=>({
    item:{Id:id,ServerId:'local'},mediaSource:{Id:row.Id,DefaultAudioStreamIndex:1,TranscodingUrl:'/play.m3u8'},
    url:'/play.m3u8',playSessionId:id
  });
  const previous=player.play(make('old',high));
  await started;
  await player.play(make('new',low));
  release();
  await assert.rejects(previous,/cancelled/);
  assert.equal(player.item.Id,'new');
  assert.equal(player.active.source.Id,low.Id);
  assert.equal(w.document.querySelectorAll('.federation-stream-info').length,1);
  assert.equal(w.document.querySelectorAll('#federation-stream-info').length,1);
});

test('local eligibility checks avoid network requests while the tab is hidden or the movie is ending',async t=>{
  const {w,player,policy,low}=await fixture(t);
  let reads=0;
  player.sources=async()=>{reads++; return [];};
  Object.defineProperty(w.document,'hidden',{value:true,configurable:true});
  await player.evaluate();
  assert.equal(reads,0);
  Object.defineProperty(w.document,'hidden',{value:false});
  player.active.confirmed=low.RunTimeTicks/1e7-16;
  await player.evaluate();
  assert.equal(reads,0);
  assert.equal(policy.tried,true);
});

test('one slow fragment cannot cancel the backup, while a full refill can',async t=>{
  const f=await fixture(t);
  const current=promoted(f);
  current.video.currentTime=4.25;
  assert.equal(f.player.reserveAction(current),'wait');
  current.video.buffered.end=()=>13;
  assert.equal(f.player.reserveAction(current),'wait');
  current.video.buffered.end=()=>15;
  assert.equal(f.player.reserveAction(current),'cancel');
});

test('a partial refill during the final check reuses the decoder and rechecks access before switching',async t=>{
  for (const revoked of [false,true]) {
    const f=await fixture(t);
    const {w,player,low,rows,core,policy}=f;
    const original=promoted(f);
    Object.assign(original.video,{currentTime:8.5,pause(){},style:{},muted:false,volume:0.4});
    original.confirmed=8.5;
    player.api={getUrl:s=>s,deviceId:()=> 'web',accessToken:()=> 'fixture'};
    player.bind=player.refreshTrackControls=player.emit=()=>{};
    const source={Id:low.Id,MediaStreams:low.Streams,TranscodingUrl:'/master.m3u8',RunTimeTicks:low.RunTimeTicks};
    let checked=0,opened=0,paused=0,plays=0;
    const backup={session:'backup',source,offset:0,video:{
      videoWidth:854,videoHeight:480,readyState:4,playbackRate:1,style:{},muted:true,
      buffered:{length:1,start:()=>0,end:()=>48},
      play:async()=>{plays++;},
      pause:()=>{paused++; original.video.currentTime=original.confirmed=10.5;}
    }};
    player.request=async()=>({Lease:'lease'});
    player.playbackInfo=async()=>({PlaySessionId:'backup',MediaSources:[source]});
    player.openSource=async()=>{opened++;return backup;};
    const disposed=[];
    player.disposeSource=e=>disposed.push(e.session);
    player.sources=async()=>{
      checked++;
      if(checked===1) original.video.buffered.end=()=>13;
      return checked===2 && revoked ? Object.assign([f.high],{singleUpgrade:true}) : rows;
    };
    w.fetch=async()=>new Response();
    await player.prepare(low,true,core.nextOffer(policy,rows,40e6,true),true);
    assert.equal(opened,1);
    assert.equal(checked,2);
    assert.equal(paused,1);
    assert.equal(plays,2);
    assert.equal(player.active,revoked?original:backup);
    assert.equal(!!policy.rescued,!revoked);
    assert.deepEqual(disposed,[revoked?'backup':'first']);
  }
});
