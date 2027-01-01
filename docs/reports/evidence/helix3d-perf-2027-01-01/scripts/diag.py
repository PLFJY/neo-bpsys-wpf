import json, os, shutil, subprocess, sys, time, csv, threading, datetime, statistics as st
base_dir='build/perf-helix3d'
base_cfg=json.load(open(f'{base_dir}/config/settings.json',encoding='utf-8'))
exe=f'{base_dir}/harness/bin/x64/Release/net10.0-windows/win-x64/Helix3DBench.exe'
variants={
 'ultra':{},
 'no-ssao':{'SsaoEnabled':False},
 'no-shadow':{'Shadows':'Off'},
 'no-bloom':{'BloomEnabled':False},
 'no-aa':{'AntiAliasing':'Off'},
 'scale1':{'RenderScale':1.0},
 'baseonly':{'SsaoEnabled':False,'Shadows':'Off','BloomEnabled':False,'AntiAliasing':'Off'},
 'baseonly-scale1':{'SsaoEnabled':False,'Shadows':'Off','BloomEnabled':False,'AntiAliasing':'Off','RenderScale':1.0},
 'scale05':{'RenderScale':0.5},
 'scale025':{'RenderScale':0.25},
 'shadowHigh':{'Shadows':'High'},
 'ssao16':{'SsaoSamples':16},
 'ssaoHalf':{'SsaoHalfResolution':True},
 'shadowHigh-ssao16-half':{'Shadows':'High','SsaoSamples':16,'SsaoHalfResolution':True},
}
def run(name, mod):
    cfg=json.loads(json.dumps(base_cfg))
    cfg['Graphics'].update(mod)
    cdir=f'{base_dir}/config-diag/{name}'
    os.makedirs(cdir,exist_ok=True)
    json.dump(cfg,open(f'{cdir}/settings.json','w',encoding='utf-8'),indent=2)
    out=f'{base_dir}/runs/diag-{name}'
    shutil.rmtree(out,ignore_errors=True); os.makedirs(out)
    env=dict(os.environ, HELIX3D_DIAG='1', HELIX3D_WARMUP_SEC='8', HELIX3D_MEASURE_SEC='25')
    p=subprocess.Popen([exe,out,cdir],stdout=open(f'{out}/console.txt','w',encoding='utf-8'),stderr=open(f'{out}/err.txt','w',encoding='utf-8'),env=env)
    samples=[]
    while p.poll() is None:
        try:
            o=subprocess.check_output(['nvidia-smi','--query-gpu=utilization.gpu,memory.used,power.draw,clocks.sm','--format=csv,noheader,nounits'],text=True,timeout=5)
            parts=[x.strip() for x in o.strip().split(',')]
            samples.append((datetime.datetime.now(datetime.timezone.utc), *[float(x) for x in parts]))
        except Exception: pass
        time.sleep(0.5)
    res=json.load(open(f'{out}/results.json',encoding='utf-8-sig'))
    ms=datetime.datetime.fromisoformat(res['measure']['startUtc'].replace('+00:00','+00:00'))
    me=datetime.datetime.fromisoformat(res['measure']['endUtc'])
    win=[s for s in samples if ms<=s[0]<=me]
    def avg(i): return round(st.mean([s[i] for s in win]),1) if win else 0
    def mx(i): return round(max([s[i] for s in win]),1) if win else 0
    fs=res['frameStats']
    row=dict(name=name, avgFps=round(fs['avgFps'],2), low1=round(fs['fps1Low'],2), p95=round(fs['p95Ms'],2), p99=round(fs['p99Ms'],2),
             meanMs=round(fs['frameTimeMeanMs'],2), maxMs=round(fs['frameTimeMaxMs'],2), gpuAvg=avg(1), gpuPeak=mx(1), vramAvg=avg(2), vramPeak=mx(2), smMHz=avg(4), power=avg(3), nGpu=len(win))
    print(json.dumps(row),flush=True)
    return row
names=sys.argv[1:] or list(variants)
rows=[]
for n in names:
    rows.append(run(n,variants[n]))
json.dump(rows,open(f'{base_dir}/runs/diag-summary.json','w'),indent=2)
