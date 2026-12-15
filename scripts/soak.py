"""Serial Windows soak runner. One private output root, one owner, STOP requests drain."""
from pathlib import Path
import argparse, ctypes, json, msvcrt, os, random, shutil, subprocess, sys, time
from datetime import datetime

def plan(i):
    block, slot = divmod(i,16)
    cases=[('stable',1),('stable',2),('Standard',3),('Blitz',2),('stable',4),('Dread',1),
           ('Standard',4),('Blitz',3),('Dread',2),('stable',3),('Standard',1),('Dread',4),
           ('Blitz',1),('Standard',2),('Dread',3),('Blitz',4)]
    if block: random.Random(299+block).shuffle(cases)
    mode,seats=cases[slot]
    def deck(values,index,tag):
        cycle,pos=divmod(index,len(values))
        random.Random(f"{tag}-{cycle}").shuffle(values)
        return values[pos]
    cap=5 if mode=="Blitz" else 10
    levels=[cap]*60 + [level for level in range(cap) for _ in range(1+int(12*(level/cap)**4))]
    index=block*4+sum(m==mode for m,n in cases[:slot])
    level=10 if mode=="Dread" else deck(levels,index,mode)
    temp=deck([1]*3+[2]*7+[3]*7+[5]*3,i,"temp")
    roles="IRONCLAD SILENT DEFECT REGENT NECROBINDER".split()
    if mode!="stable": roles.append("FOOL")
    rng=random.Random(12983+i)
    team=rng.choices(roles,k=seats)
    if mode=='Dread' and (index%2==0 or block==0): team[0]='DEFECT'
    return dict(i=i, branch='stable' if mode=='stable' else 'beta',mode='Standard' if mode=='stable' else mode,
                seats=seats,team=team,ascension=level,temperature=temp,seed=f"S14X{i:07d}",short=block==0)

def free():
    v=(ctypes.c_ulonglong*8)()
    v[0]=64
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(v)): raise ctypes.WinError()
    return v[4]//1048576, v[2]//1048576

def required_commit(seats, solo_ai=False):
    # MiB of additional private allocations. File-backed working sets can be
    # paged out. The single-player inference process has a separate model.
    return 900 + 1500 * seats + (1250 if solo_ai and seats == 1 else 0)


def run(a):
    root=a.output.resolve()
    root.mkdir(exist_ok=True,parents=True)
    lock=(root/'queue.lock').open('a+b')
    lock.seek(0)
    msvcrt.locking(lock.fileno(),msvcrt.LK_NBLCK,1)
    stop=root/'STOP'
    def save(name,x):
        tmp=root/(name+'.tmp')
        tmp.write_text(json.dumps(x,ensure_ascii=False,indent=2),encoding='utf8')
        for attempt in range(12):
            try:
                os.replace(tmp,root/name)
                return
            except PermissionError:
                # Windows readers may briefly deny FILE_SHARE_DELETE. A missed
                # heartbeat must never orphan the game and its controller.
                if attempt==11:
                    if name=='state.json':
                        return
                    raise
                time.sleep(.05)
    def status(phase,**kw):
        save('state.json',dict(pid=os.getpid(),at=datetime.now().isoformat(),phase=phase,**kw))
    def disk():
        return min(shutil.disk_usage(p).free for p in (root,os.environ['TEMP']))//2**30
    cursor=root/'cursor.json'
    q=json.loads(cursor.read_text()) if cursor.exists() else dict(next=0,todo=[],bad=0,serial=0)
    # Unlike STOP, this marker leaves the in-flight batch and its replays intact.
    finish_after_case=root/'DRAIN_AFTER_CASE'
    while not stop.exists() and not finish_after_case.exists():
        if not q['todo']:
            q['todo']=list(range(q['next'],q['next']+16))
            q['next']+=16
        commit,ram=free()
        options=[plan(i) for i in q['todo']]
        job=next((j for j in options if commit>=required_commit(j['seats'], j['branch']!='stable')),None)
        # A backlog of multiplayer seeds must not block the next solo seed.
        # Every new block contains one stable solo game; retain all skipped jobs.
        if not job and commit>=required_commit(1):
            q['todo'].extend(range(q['next'],q['next']+16))
            q['next']+=16
            continue
        if disk()<10 or not job:
            status('waiting',free=[commit,ram],disk=disk(),pending=q['todo'])
            time.sleep(30)
            continue
        stable=job['branch']=='stable'
        game=a.stable if stable else a.beta
        info=json.loads((game/'release_info.json').read_bytes())
        if info['version']!=('v0.111.1' if stable else 'v0.115.0'):
            status('version-changed',release=info)
            return
        job.update(version=info['version'],commit=info['commit'],menus='local' if stable else 'advisor',budget=[20000,30000] if job['short'] else [1000000,3000000])
        multi=job['seats']>1
        directory=root/('case-%07d'%q['serial'])
        q['serial']+=1
        save('cursor.json',q)
        directory.mkdir()
        save(directory.name+'/plan.json',job)
        cmd=[sys.executable,'-B','-u',Path(__file__).with_name(('multi' if multi else 'solo')+'-batch.py'),
             '--game',game,'--ritsu',a.ritsu,'--package',a.package,'--output',directory,
             '--game-mode',job['mode'],'--temperature',job['temperature'],'--ascension',job['ascension'],
             '--characters',*job['team'],'--seed',job['seed'],'--cores',2,'--memory',100 if job['seats']>=3 else 250,'--run-seconds',14400]
        if stable: cmd+=['--local-menus']
        if job['short']: cmd+=['--min-search',20000,'--max-search',30000,'--max-battles',2]
        if multi: cmd+=['--stall-seconds',180]
        env=dict(os.environ,COOP_SOAK_RESERVE='1',DOTNET_PROCESSOR_COUNT='2',DOTNET_gcServer='0',DOTNET_GCHeapHardLimit='60000000',
                 OMP_NUM_THREADS='1',MKL_NUM_THREADS='1',OPENBLAS_NUM_THREADS='1',PYTHONUTF8='1')
        if job['seats']==4:
            env.update(DOTNET_GCHeapHardLimit='50000000',DOTNET_GCConserveMemory='7',DOTNET_PROCESSOR_COUNT='1')
        pressure=directory/'low-commit'
        env['COOP_SOAK_PRESSURE']=str(pressure)
        low_since=None
        reason=None
        start=time.monotonic()
        draining=None
        with (directory/'runner.log').open('wb') as log:
            child=subprocess.Popen(list(map(str,cmd)),stdout=log,stderr=subprocess.STDOUT,env=env,
                 creationflags=subprocess.CREATE_NO_WINDOW|subprocess.BELOW_NORMAL_PRIORITY_CLASS)
            while child.poll() is None:
                commit,ram=free()
                now=time.monotonic()
                if stop.exists() and draining is None: draining=now
                status('draining' if draining else 'running',child=child.pid,case=directory.name,job=job,
                       seconds=int(now-start),free=[commit,ram])
                if commit<1350 and not pressure.exists():
                    pressure.touch()
                elif commit>1750:
                    pressure.unlink(missing_ok=True)
                if commit>=768:
                    low_since=None
                elif low_since is None:
                    low_since=now
                if commit<512 or (low_since is not None and now-low_since>=4) or disk()<7:
                    reason='resource'
                if now-start>(900 if job['short'] else 14000): reason='timeout'
                if draining and now-draining>100: reason='stop'
                if reason:
                    child.terminate() # batch owns a kill-on-close Windows job
                    child.wait(timeout=30)
                    break
                time.sleep(1 if commit<1750 else 4)
        summary=next(directory.glob('*/summary.json'),None)
        result=json.loads(summary.read_bytes())[0] if summary else {}
        record=dict(job,case=directory.name,result=result,code=child.returncode,reason=reason)
        history=root/'history.jsonl'
        if history.exists() and history.stat().st_size>4000000: os.replace(history,root/'previous.jsonl')
        with history.open('a',encoding='utf8') as out: print(json.dumps(record),file=out)
        # A resource interruption in a queued replay must not consume the
        # unrelated main job before it has even started.
        if reason!='stop' and not (reason=='resource' and not list(directory.glob('*/build.json'))):
            q['todo'].remove(job['i'])
        bad=not result or (result.get('outcome') or result.get('terminal',{}).get('outcome')) in ('harness-error','process-exit','client-exit')
        q['bad']=q['bad']+1 if bad else 0
        save('cursor.json',q)
        if finish_after_case.exists():
            stop.touch(exist_ok=True)
            break
        owned=sorted(p for p in root.glob('case-???????') if p.name[5:].isdigit() and (p/'plan.json').is_file())
        for old in owned[:-64]:
            if old.resolve()==old and old.parent==root and not old.is_symlink():
                shutil.rmtree(old)
        if reason=='resource' and q['bad']<3 and disk()>=10:
            status('cooldown',case=directory.name)
            for _ in range(30):
                if stop.exists(): break
                time.sleep(2)
            continue
        if q['bad']>=4 or reason=='resource':
            status('needs-review',case=directory.name,reason=reason)
            return
        time.sleep(6)
    status('stopped')

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    for arg in ('output','stable','beta','package','ritsu'): parser.add_argument('--'+arg,type=Path,required=True)
    run(parser.parse_args())


