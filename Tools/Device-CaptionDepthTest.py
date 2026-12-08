"""Run fixed/adaptive playback on the same generated 8K clip and check OU and fallback on PICO."""
import argparse
import datetime as dt
import json
import math
from pathlib import Path
import re
import shutil
import statistics
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--serial', required=True)
    parser.add_argument('--apk', type=Path, default=ROOT/'Builds/CaptionDepthRegression.apk')
    parser.add_argument('--fixtures', type=Path, default=ROOT/'TestMedia/CaptionDepth')
    captures = parser.add_mutually_exclusive_group()
    captures.add_argument('--readout-stills', action='store_true',
                          help='Capture independent near, far, paused and fallback readouts.')
    captures.add_argument('--near-readout', nargs='?', choices=('standard','low'), const='standard',
                          help='Capture a settled near subtitle. The low case uses lower, world-locked text without a background.')
    parser.add_argument('--soft-surfaces', action='store_true',
                        help='Use the generated low-contrast wide-disparity OU fixture for readout captures.')
    parser.add_argument('--adb', default=shutil.which('adb') or 'adb')
    parser.add_argument('--aapt', default=r'C:\Program Files\Unity\Hub\Editor\6000.3.23f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK\build-tools\36.0.0\aapt.exe')
    args = parser.parse_args()
    stills = args.readout_stills or args.near_readout
    if args.soft_surfaces and not stills:
        parser.error('--soft-surfaces requires --readout-stills or --near-readout')
    badging = subprocess.check_output([args.aapt, 'dump', 'badging', str(args.apk)])
    package = re.search(rb"^package: name='([^']+)'", badging).group(1).decode()
    if package != 'com.linxyi.LsVRPlayer.captiondepthqa':
        raise ValueError('Use the isolated caption-depth regression APK')
    external = '/sdcard/Android/data/' + package + '/files/'
    logs = ROOT/'Docs/Validation'/('caption-depth-'+uuid.uuid4().hex[:12])
    logs.mkdir(parents=True)
    print(logs, flush=True)
    report = {'checks': [], 'playback': {}, 'passed': False}

    def adb(*command, check=True, data=None):
        return subprocess.run([args.adb, '-s', args.serial, *command], check=check, input=data,
                              capture_output=True, timeout=120)

    assert adb('get-state').stdout.strip() == b'device'
    assert adb('shell', 'getprop', 'ro.product.model').stdout.strip() == b'A8110'
    if adb('shell', 'pm', 'path', package, check=False).stdout.strip():
        raise RuntimeError('Regression package already installed. A fresh installation is required.')
    adb('shell', 'test', '!', '-e', '/sdcard/Android/data/' + package)
    device_now = int(adb('shell', 'date', '+%s').stdout)
    started = time.monotonic()
    stage = 'files/depth-command.tmp'
    active = False

    def read():
        raw = adb('exec-out', 'cat', external+'playback-diagnostics.json', check=False).stdout
        try:
            state = json.loads(raw)
        except ValueError:
            return None
        if active:
            health(state)
        return state

    def fresh(state):
        stamp = dt.datetime.fromisoformat(state['timestampUtc'].replace('Z','+00:00')).timestamp()
        return abs(device_now + time.monotonic() - started - stamp) < 4.5

    def health(state):
        assert fresh(state), 'Stale headset diagnostics'
        assert all(state.get(k) for k in ('hasFocus','presenceKnown','userPresent')), 'Lost focus or headset presence'

    def wait(predicate, timeout=25):
        end = time.monotonic()+timeout
        while time.monotonic() < end:
            state = read()
            if state and predicate(state):
                return state
            time.sleep(.18)
        raise RuntimeError('Timed out during '+report.get('action','startup'))

    def command(action, **fields):
        report['action'] = action
        adb('shell','run-as',package,'rm','-f','files/command-result.json')
        transfer=logs/'command.json'
        transfer.write_text(json.dumps(dict(action=action,**fields)),encoding='utf-8')
        adb('push',str(transfer),external+'stage.json')
        adb('shell','run-as',package,'cp',external+'stage.json',stage)
        adb('shell','run-as',package,'mv',stage,'files/command.json')
        end = time.monotonic()+8
        while time.monotonic() < end:
            read()
            raw = adb('exec-out','run-as',package,'cat','files/command-result.json',check=False).stdout
            try:
                result = json.loads(raw)
                if result['action'] == action and result['accepted']:
                    return
            except ValueError:
                pass
            time.sleep(.15)
        raise RuntimeError('No confirmation for '+action)

    def check(label):
        report['checks'].append(label)
        print('PASS',label,flush=True)

    def press(name):
        for down in (False, True, False):
            command('ui-pointer',preset=0,name=name,value=.5,flag=down)

    def capture(name):
        directory=ROOT/'Docs/Captures'/logs.name
        directory.mkdir(parents=True,exist_ok=True)
        (directory/name).write_bytes(adb('exec-out','screencap','-p').stdout)

    def fixture(name, value):
        path=logs/name
        path.write_text(json.dumps(value,ensure_ascii=False),encoding='utf-8')
        adb('push',str(path),external+name)

    def displayed(state):
        match=re.search(r'前景估距 约 ([0-9.]+) m\s+·\s+字幕距离 ([0-9.]+) m',state['captionDepthReadout'])
        return tuple(map(float,match.groups())) if match else (0,0)

    def readout_stills(stem, settings):
        uri='file://'+external+stem
        record=dict(uri=uri+'.mp4',name=stem+'.mp4',subtitle=uri+'.srt',subtitleSelection=1,
                    directory='file://'+external,formatLocked=True,view=dict(projection=1,stereo=2,
                    half=False,brightness=1,panoramaZoom=1,distance=3.5,width=4.5,fisheyeFov=180))
        settings.update(history=[record],automaticCaptionDepth=True,showCaptionDepthReadout=True,subtitleFollow=True)
        if args.near_readout == 'low':
            settings.update(subtitleFollow=False,subtitleSize=52,subtitleOffset=-1.5,subtitleStyle={'background':0})
        report['scope']='Single focused near frame' if args.near_readout else 'Independent focused near, far, paused and fallback frames'
        if args.near_readout:
            report['nearPlacement']=args.near_readout
        report['readouts']={}
        scenes = [('near',22000)] if args.near_readout else [('near',22000),('far',1200),('fallback',33000)]
        for name,position in scenes:
            report['action']='readout-'+name
            adb('shell','am','force-stop',package)
            adb('shell','rm','-f',external+'playback-diagnostics.json')
            record['position']=position
            fixture('settings.json',settings)
            adb('shell','input','keyevent','KEYCODE_WAKEUP')
            adb('shell','am','start','-n',package+'/com.unity3d.player.UnityPlayerActivity','--es','video',uri+'.mp4')

            def scene(s):
                report['lastReadoutFrame']={k:s[k] for k in ('timestampUtc','hasFocus','userPresent','captionDepthReadout','captionDepthSamples')}
                report['lastReadoutFrame'].update(position=s['snapshot']['position'],playing=s['snapshot']['playing'])
                if not (s['hasFocus'] and fresh(s) and s['snapshot']['playing'] and s['captionDepthSamples']>=2
                        and position<s['snapshot']['position']<position+6500):
                    return False
                estimate,distance=displayed(s)
                if name=='far': return 4<estimate<12 and 4<distance<=5.5
                if name=='near':
                    if args.soft_surfaces:
                        if not (.30 < estimate < .60 and .35 <= distance < .60):
                            return False
                        # At a lower caption the head-direction subject can require more
                        # vergence than the local foreground. Check both obligations.
                        target = 1/estimate + .025
                        if args.near_readout == 'low':
                            target = max(target, s['captionDepthSubjectInverse'] * math.hypot(1, settings['subtitleOffset']/3))
                        return (abs(1/distance-target)<.22
                                and '头部前方' in s['captionDepthReadout'] and '阅读中' in s['captionDepthReadout'])
                    return 0<estimate<1.6 and 0<distance<1.3
                return '前景估距 —' in s['captionDepthReadout'] and '字幕距离 3.00 m' in s['captionDepthReadout']

            s=wait(scene,20)
            capture(name+'.png')
            report['readouts'][name]={k:s[k] for k in ('timestampUtc','hasFocus','userPresent','captionDepthReadout',
                                      'captionDepthDistance','captionDepthForegroundInverse','captionDepthSubjectInverse','captionDepthSamples',
                                      'captionDepthMatches','captionDepthMainMs','captionDepthWorkerMs')}
            check(name+' on-device readout')
            if name=='near' and not args.near_readout:
                command('pause')
                paused=wait(lambda v: fresh(v) and v['hasFocus'] and not v['snapshot']['playing']
                            and '已暂停' in v['captionDepthReadout'])
                later=wait(lambda v: fresh(v) and v['timestampUtc']!=paused['timestampUtc'])
                assert 0<displayed(paused)[0]<1.6 and later['captionDepthReadout']==paused['captionDepthReadout'], 'Paused readout lost its estimate'
                if args.soft_surfaces:
                    assert .35<=displayed(paused)[1]<.60, 'Paused close subtitle returned to the old distance'
                report['pausedReadout']=paused['captionDepthReadout']
                check('paused near readout retains both distances')

    def open_clip(stem, layout, projection=1):
        command('open',uri='file://'+external+stem+'.mp4',name=stem+'.mp4')
        wait(lambda s: s['snapshot']['state']==3 and s['snapshot']['playing'])
        command('projection',projection=projection,stereo=layout)
        command('subtitle',uri='file://'+external+stem+'.srt')
        expected = 'Equirect360' if projection == 2 else 'Equirect180'
        wait(lambda s: s['caption'] and s['projection']==expected and s['stereo']==('SideBySide' if layout==1 else 'TopBottom'))

    def run_video(label, adaptive):
        command('pause')
        wait(lambda s: not s['snapshot']['playing'])
        command('caption-depth',flag=adaptive)
        command('seek',position=0)
        wait(lambda s: s['snapshot']['position']<150 and not s['snapshot']['playing'] and s['captionDepthAutomatic']==adaptive)
        command('play')
        state = wait(lambda s: s['snapshot']['playing'] and s['snapshot']['position']<4500)
        rows = []
        report['playback'][label] = rows
        deadline = time.monotonic()+49
        while time.monotonic() < deadline:
            snap = state['snapshot']
            assert snap['playing'] and snap['state']==3 and not snap['error'], 'Playback interrupted'
            assert snap['width']==7680 and snap['height']==3840
            if not rows or rows[-1]['stamp'] != state['timestampUtc']:
                row = {k:state[k] for k in ('unityFps','frames','captionDepthDistance','captionDepthOffset','captionDepthSamples',
                       'captionDepthTracking','captionDepthStatus','captionDepthMatches','captionDepthMainMs','captionDepthWorkerMs','captionDepthReadout')}
                row.update({k:state[k] for k in ('captionDepthForegroundInverse','captionDepthSubjectInverse')})
                row.update(position=snap['position'],dropped=snap['dropped'],stamp=state['timestampUtc'])
                if rows:
                    assert 0 < row['position'] - rows[-1]['position'] < 4200, 'Interrupted playback clock'
                rows.append(row)
            if snap['position']>=42000:
                break
            time.sleep(.3)
            state = wait(lambda s: True)
        assert len(rows)>=18 and rows[-1]['position']>=42000
        steady = [r for r in rows if 3500 < r['position'] < 42000]
        report[label] = dict(medianFps=statistics.median(r['unityFps'] for r in steady),
                             minimumFps=min(r['unityFps'] for r in steady),
                             droppedDelta=steady[-1]['dropped']-steady[0]['dropped'])
        check(label+' continuous 8K playback')
        return steady

    stems = ['CaptionDepth.VR180.SBS.3840','CaptionDepth.VR180.OU.1024','CaptionDepth.VR360.SBS.1024']
    readout_stem = 'CaptionDepthSoft.VR180.OU.1024' if args.soft_surfaces else stems[1]
    installed = False
    try:
        result=adb('install',str(args.apk))
        installed=b'Success' in result.stdout
        assert installed
        adb('shell','mkdir','-p',external)
        # Consent/settings fixtures belong solely to this newly installed validation package.
        fixture('privacy-consent.json',{'version':'2026-10-17.1','acceptedAtUtc':dt.datetime.now(dt.timezone.utc).isoformat()})
        settings=dict(version=3,language=1,formatDetection=0,volume=0,speed=1,
                      autoHide=True,subtitleFollow=False,subtitleSize=42,subtitleOffset=-.75,subtitleDistance=3,
                      subtitleStyle={'background':2,'backgroundOpacity':.6})
        fixture('settings.json',settings)
        for stem in ([readout_stem] if stills else stems):
            for suffix in ('.mp4','.srt'):
                file=args.fixtures/(stem+suffix)
                adb('push',str(file),external+file.name)
        if stills:
            report['softSurfaces'] = args.soft_surfaces
            readout_stills(readout_stem,settings)
            report['passed']=True
            return
        adb('shell','input','keyevent','KEYCODE_WAKEUP')
        adb('shell','monkey','-p',package,'-c','android.intent.category.LAUNCHER','1')
        health(wait(lambda s: all(s.get(k) for k in ('hasFocus','presenceKnown','userPresent')),timeout=180))
        active=True
        open_clip(stems[0],1)
        command('pause')
        wait(lambda s:s['caption'] and not s['snapshot']['playing'] and s['captionDepthReadout']=='')
        command('menu',flag=True)
        command('tab',name='字幕')
        press('位置')
        press('在 VR 字幕旁显示测距')
        wait(lambda s:'前景估距 —' in s['captionDepthReadout'] and '固定距离' in s['captionDepthReadout'])
        press('自动适配（实验性）')
        wait(lambda s: s['captionDepthAutomatic'])
        press('固定距离')
        wait(lambda s: not s['captionDepthAutomatic'])
        command('menu',flag=False)
        fixed=run_video('fixed',False)
        assert all(abs(r['captionDepthDistance']-3)<.01 and r['captionDepthSamples']==0 for r in fixed)
        auto=run_video('adaptive',True)
        before=[r['captionDepthDistance'] for r in auto if 4000<r['position']<8000]
        after=[r['captionDepthDistance'] for r in auto if 8500<r['position']<12000]
        assert before and after and min(before)>3.5 and abs(statistics.median(before)-statistics.median(after))<.25
        check('distant scene and brief foreground crossing')
        assert any(abs(r['captionDepthOffset'])>.045 and r['captionDepthDistance']>2 for r in auto if 15000<r['position']<21000), 'Localized foreground did not trigger a vertical detour'
        assert any(r['captionDepthTracking'] and r['captionDepthDistance']<1.65 for r in auto if 24500<r['position']<31000), 'Persistent foreground did not pull the caption forward'
        assert any(not r['captionDepthTracking'] and abs(r['captionDepthDistance']-3)<.08 for r in auto if 35000<r['position']<38000), 'Duplicate eyes did not fall back'
        check('localized avoidance, persistent foreground and duplicate-eye fallback')
        distant=next(r for r in auto if 5000<r['position']<8000)
        near=next(r for r in auto if 26000<r['position']<30000)
        avoided=next(r for r in auto if 16000<r['position']<20000 and abs(r['captionDepthOffset'])>.045
                     and r['captionDepthForegroundInverse']>0)
        fallback=next(r for r in auto if 35000<r['position']<38000 and not r['captionDepthTracking'])
        assert 4<displayed(distant)[0]<12 and abs(displayed(distant)[1]-distant['captionDepthDistance'])<.05
        assert 0<displayed(near)[0]<1.6 and abs(displayed(near)[1]-near['captionDepthDistance'])<.05
        assert displayed(avoided)[0]>3 and abs(displayed(avoided)[0]-1/avoided['captionDepthForegroundInverse'])<.1, +            'The readout must use the foreground at the shifted position'
        assert '前景估距 —' in fallback['captionDepthReadout'] and '字幕距离 3.00 m' in fallback['captionDepthReadout']
        report['readouts']={k:r['captionDepthReadout'] for k,r in [('far',distant),('near',near),('avoided',avoided),('fallback',fallback)]}
        check('visible distances for far, near, avoided and unmeasurable foregrounds')
        command('caption-follow',flag=True)
        open_clip(stems[1],2)
        wait(lambda s: s['captionDepthTracking'])
        command('seek',position=22500)
        wait(lambda s: s['snapshot']['position']>22500 and s['captionDepthTracking']
             and s['captionDepthDistance']<1.65 and 0<displayed(s)[0]<1.6)
        command('pause')
        paused=wait(lambda s: not s['snapshot']['playing'] and s['captionDepthTracking'])
        later=wait(lambda s:s['timestampUtc']!=paused['timestampUtc'])
        assert abs(paused['captionDepthDistance']-later['captionDepthDistance'])<.01
        assert 0<displayed(paused)[0]<1.6, 'Pausing erased a valid foreground measurement'
        assert later['captionDepthReadout']==paused['captionDepthReadout'] and '已暂停' in later['captionDepthReadout']
        capture('DepthReadout.png')
        check('OU, seek and paused reading position')
        command('menu',flag=True)
        command('tab',name='字幕')
        press('位置')
        command('localization-inspect')
        result=json.loads(adb('exec-out','run-as',package,'cat','files/command-result.json').stdout)
        labels={label['text'] for label in result['labels']}
        assert {'固定距离','自动适配（实验性）','部分片源的估距可能波动，观看不适时可切回固定距离。',
                '视觉高度','在 VR 字幕旁显示测距'}<=labels and '字幕距离' not in labels
        capture('Position.png')
        press('在 VR 字幕旁显示测距')
        wait(lambda s:s['caption'] and s['captionDepthReadout']=='')
        press('在 VR 字幕旁显示测距')
        wait(lambda s:'已暂停' in s['captionDepthReadout'])
        check('adaptive controls on the headset')
        command('menu',flag=False)
        command('eyes',flag=True)
        command('seek',position=21500)
        command('play')
        wait(lambda s: 22000<s['snapshot']['position']<31000 and s['captionDepthTracking']
             and 0<=s['captionDepthForegroundInverse']<.12 and s['captionDepthDistance']>4)
        command('eyes',flag=False)
        command('panorama-zoom',value=2)
        command('seek',position=1000)
        wait(lambda s: s['panoramaZoom']==2 and 1000<s['snapshot']['position']<8000 and s['captionDepthTracking']
             and .20<s['captionDepthForegroundInverse']<.6)
        check('swapped eye order and panorama zoom')
        open_clip(stems[2],1,projection=2)
        command('caption-settings',distance=5.99,size=42,offset=-.75,preset=3)
        command('seek',position=1200)
        far=wait(lambda s: 1200<s['snapshot']['position']<8000 and s['captionDepthTracking']
                 and .21<s['captionDepthForegroundInverse']<.42 and 2<s['captionDepthDistance']<3.65)
        assert (far['snapshot']['width'],far['snapshot']['height'])==(4096,1024)
        command('seek',position=12000)
        low=wait(lambda s: 12000<s['snapshot']['position']<20000 and s['captionDepthTracking']
                 and s['captionDepthForegroundInverse']>.73)
        command('caption-settings',distance=5.99,size=42,offset=.60,preset=3)
        high=wait(lambda s: low['snapshot']['position']<s['snapshot']['position']<21000 and s['captionDepthTracking']
                  and .19<s['captionDepthForegroundInverse']<.45 and abs(s['captionDepthOffset'])<.008)
        report['heightChange']={key:state['captionDepthForegroundInverse'] for key,state in
                                [('far',far),('inForegroundBand',low),('aboveBand',high)]}
        check('VR360 SBS, moving the caption above a foreground band')
        command('caption-depth',flag=False)
        wait(lambda s: not s['captionDepthAutomatic'] and abs(s['captionDepthDistance']-3)<.01)
        command('caption-depth',flag=True)
        command('projection',projection=2,stereo=0)
        wait(lambda s: s['captionDepthAutomatic'] and not s['captionDepthTracking'] and '单眼' in s['captionDepthReadout'])
        command('projection',projection=0,stereo=1)
        wait(lambda s: s['caption'] and '平面字幕' in s['captionDepthStatus'] and s['captionDepthReadout']=='')
        check('mode toggling, mono and flat projection')
        report['passed']=True
    except Exception as error:
        report['error']=str(error)
        try:
            last=json.loads(adb('exec-out','cat',external+'playback-diagnostics.json',check=False).stdout)
            report['failureState']={k:last.get(k) for k in ('timestampUtc','snapshot','hasFocus','presenceKnown','userPresent',
                                    'captionDepthStatus','captionDepthAutomatic','captionDepthTracking','captionDepthMatches','captionDepthSamples')}
        except ValueError:
            pass
        raise
    finally:
        if installed:
            adb('shell','am','force-stop',package)
            removed=adb('uninstall',package,check=False)
            report['cleanup']=(b'Success' in removed.stdout
                               and not adb('shell','pm','path',package,check=False).stdout.strip()
                               and adb('shell','test','!','-e',external,check=False).returncode==0)
            if not report['cleanup']:
                report['passed']=False
        (logs/'report.json').write_text(json.dumps(report,indent=2,ensure_ascii=False),encoding='utf-8')
        if installed and not report['cleanup']:
            raise RuntimeError('Isolated app cleanup failed')


if __name__ == '__main__':
    main()
