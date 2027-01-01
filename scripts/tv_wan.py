#!/usr/bin/env python3
"""Run from a Federation checkout with Podman, tc/netem and Jellyfin 12.4.
Usage: python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip
Only disposable fixture namespaces are shaped. No live accounts, hardware or internet peer.
"""
import argparse,ipaddress,json,os,re,sys,time,zipfile,subprocess,tempfile,shutil,urllib.parse
from pathlib import Path
sys.path.insert(0,str(Path.cwd()/'scripts'))
os.environ.setdefault("JELLYFIN_TEST_IMAGE","docker.io/jellyfin/jellyfin:12.4")
import federation_standby_smoke as lab
import federation_metadata_smoke as qa
def run(*args):
    p=subprocess.run(args,text=True,capture_output=True,timeout=25)
    if p.returncode: raise RuntimeError('Fixture networking failed. Check rootless Podman and tc netem.')
    return p.stdout.strip()
def shape(peer,ms,rate):
    name=peer['name']
    if not re.fullmatch(r'fed-standby-(one|two)-[a-f0-9]{10}',name):
        raise RuntimeError('Unexpected fixture name')
    pid=run('podman','inspect','--format','{{.State.Pid}}',name)
    ns='/proc/'+pid+'/ns/net'
    if int(pid)<=1 or os.readlink(ns)==os.readlink('/proc/self/ns/net'):
        raise RuntimeError('Refusing non-fixture network namespace')
    cmd=['podman','unshare','nsenter','--net='+ns,'tc','qdisc']
    run(*cmd,'replace','dev','eth0','root','netem','delay',str(ms)+'ms','rate',str(rate)+'mbit','limit','2000')
    assert 'netem' in run(*cmd,'show','dev','eth0')
def test(receiver,friends,item,movie):
    base=receiver['base']
    header={'Authorization':'MediaBrowser Client="Moonfin for Android TV", Device="Fire TV Cube", DeviceId="qa-fire-cube", Version="3.2.0"'}
    session=qa.request(base,'/Users/AuthenticateByName',header,{'Username':'qa-viewer','Pw':''})
    viewer={'Authorization':'MediaBrowser Token="'+session['AccessToken']+'"','User-Agent':'Mozilla/5.0 (compatible; Moonfin/3.2.0)'}
    profile={'MaxStreamingBitrate':3000000,'DirectPlayProfiles':[],'TranscodingProfiles':[{'Container':'ts','Type':'Video','VideoCodec':'h264','AudioCodec':'aac','Protocol':'hls','Context':'Streaming','MaxAudioChannels':'2','MinSegments':1,'BreakOnNonKeyFrames':True}],'SubtitleProfiles':[], 'CodecProfiles':[], 'ContainerProfiles':[]}
    body={'UserId':receiver['viewer_id'],'DeviceProfile':profile,'MaxStreamingBitrate':3000000,'IsPlayback':True,'EnableDirectPlay':False,'EnableDirectStream':False,'EnableTranscoding':True,'AllowVideoStreamCopy':False,'AllowAudioStreamCopy':False}
    # Published ports may bypass eth0. Fetch peer responses inside the
    # receiver namespace so control and media both cross the shaped link.
    pid=run('podman','inspect','--format','{{.State.Pid}}',receiver['name'])
    ips={}
    for peer in friends:
        ip=run('podman','inspect','--format','{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}',peer['name'])
        assert ipaddress.ip_address(ip).is_private
        ips[peer['name']]=ip
    def wan(peer,path):
        cmd=['podman','unshare','nsenter','--net=/proc/'+pid+'/ns/net',sys.executable,'-c',
             "import http.client,sys;c=http.client.HTTPConnection(sys.stdin.readline().strip(),8096,timeout=35);c.request('GET',sys.stdin.read());r=c.getresponse();assert r.status==200,r.status;sys.stdout.buffer.write(r.read(16*1024**2))"]
        p=subprocess.run(cmd,input=(ips[peer['name']]+'\n'+path).encode(),capture_output=True,timeout=40)
        if p.returncode:raise RuntimeError('Peer request failed')
        return p.stdout
    def get(url):
        for h in friends+[receiver]:
            for key in ('host','base'):
                if url.startswith(h[key]+'/'):
                    return qa.request(base,url[len(h[key]):],viewer,raw=True)[1] if h is receiver else wan(h,url[len(h[key]):])
        if url.startswith('/') and not url.startswith('//'):return qa.request(base,url,viewer,raw=True)[1]
        raise RuntimeError("Unknown fixture route")
    def urls(data):
        return [line.strip() for line in data.decode().splitlines() if line and not line.startswith('#')]
    for ms,rate in args.link or [(7,80),(135,18),(175,5)]:
        for peer in friends:shape(peer,ms,rate)
        if args.alternate_ms:
            shape(friends[1],args.alternate_ms,rate)
        t=time.perf_counter()
        wan(friends[0],'/System/Info/Public')
        measured=round(1000*(time.perf_counter()-t))
        print('PROBE',ms,measured,flush=True);assert measured>=ms*.80,measured
        for trial in range(args.trials):
            t=time.perf_counter()
            def now():return round(time.perf_counter()-t,3)
            info=qa.request(base,'/Items/'+item+'/PlaybackInfo?userId='+receiver['viewer_id'],viewer,body)
            s=next(s for s in info['MediaSources'] if s['Id'].replace('-','')==item.replace('-',''))
            stats=dict(delay_ms=ms,alternate_ms=args.alternate_ms or ms,link_mbps=rate,http_probe_ms=measured,trial=trial+1,info_s=now())
            master=urls(get(s['TranscodingUrl']))
            stats.update(master_s=now(),variants=len(master))
            playlist=get(master[0])
            stats.update(playlist_s=now())
            chunks=urls(playlist)
            durations=[float(x) for x in re.findall(r'#EXTINF:([\d.]+)',playlist.decode())]
            assert len(chunks)>=3 and len(durations)>=3
            stats['owner_direct']=any(chunks[0].startswith(f['host']+'/') for f in friends)
            for n,url in enumerate(chunks[:3]):
                data=get(url)
                assert data[0]==71
                if n==0:
                    stats.update(segment_s=now(),first_bytes=len(data))
                    p=subprocess.run(['podman','exec','-i',receiver['name'],'/usr/lib/jellyfin-ffmpeg/ffmpeg','-v','error','-nostdin','-threads','2','-probesize','256k','-analyzeduration','200000','-f','mpegts','-i','pipe:0','-frames:v','1','-f','framehash','pipe:1'],input=data,capture_output=True,timeout=20)
                    assert p.returncode==0 and re.search(rb'(?m)^0,\s+',p.stdout)
                    stats.update(frame_s=now())
                else:
                    stats['seg'+str(n+1)+'_s']=now()
            stats.update(buffer_margin_s=round(sum(durations[:2])-(now()-stats['frame_s']),3))
            print('RESULT',json.dumps(stats),flush=True)
            play={'ItemId':item,'PlaySessionId':info['PlaySessionId'],'MediaSourceId':s['Id'],'PlayMethod':'Transcode'}
            qa.request(base,'/Sessions/Playing',viewer,play,expected=204)
            qa.request(base,'/Sessions/Playing/Stopped',viewer,dict(play,PositionTicks=10000000),expected=204)
            time.sleep(1)
if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive',type=Path)
    parser.add_argument('--link',type=int,action='append',nargs=2,metavar=('DELAY_MS','MBPS'))
    parser.add_argument('--trials',type=int,default=2)
    parser.add_argument('--alternate-ms',type=int,help='Override one owner delay to simulate a slow duplicate')
    args=parser.parse_args()
    if args.alternate_ms is not None and not 1<=args.alternate_ms<=10000:
        parser.error('Use 1 to 10000 ms for the second owner.')
    if not 1<=args.trials<=20 or any(not 1<=ms<=2000 or not 1<=rate<=10000 for ms,rate in args.link or []):
        parser.error('Use 1 to 20 trials, 1 to 2000 ms, and 1 to 10000 Mbps.')
    with tempfile.TemporaryDirectory() as tmp:
        qa.REPO=Path(tmp)
        dst=qa.REPO/'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll'
        dst.parent.mkdir(parents=True)
        with zipfile.ZipFile(args.archive) as z:
            dst.write_bytes(z.read(dst.name))
            print('VERSION',json.loads(z.read('meta.json'))['version'],flush=True)
        # Keep synthetic media, test sessions and logs inside the temporary
        # directory so the fixture does not accumulate files across runs.
        tempfile.tempdir=tmp
        lab.smoke(recovery=test,mkv=True,isolated=True)
