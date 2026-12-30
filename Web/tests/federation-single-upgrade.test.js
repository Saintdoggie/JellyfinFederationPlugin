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
