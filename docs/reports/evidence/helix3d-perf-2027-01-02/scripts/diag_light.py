import json, os, shutil, subprocess, time, datetime, csv, statistics, sys
base_dir='build/perf-helix3d'
exe=f'{base_dir}/harness/bin/x64/Release/net10.0-windows/win-x64/Helix3DBench.exe'
def run(name,cfgname,res,cap):
    cdir=f'{base_dir}/config-diag-1080/{cfgname}'
    out=f'{base_dir}/runs/{name}'; shutil.rmtree(out,ignore_errors=True); os.makedirs(out)
    env=dict(os.environ, HELIX3D_DIAG='1', HELIX3D_BENCH_RES=res, HELIX3D_WARMUP_SEC='4', HELIX3D_MEASURE_SEC='12', HELIX3D_MAX_FPS=str(cap), HELIX3D_TOPMOST='1')
    p=subprocess.Popen([exe,out,cdir],stdout=open(f'{out}/console.txt','w',encoding='utf-8'),stderr=open(f'{out}/err.txt','w',encoding='utf-8'),env=env)
    samples=[]
    while p.poll() is None:
        try:
            o=subprocess.check_output(['nvidia-smi','--query-gpu=utilization.gpu,memory.used,power.draw,clocks.sm,temperature.gpu','--format=csv,noheader,nounits'],text=True,timeout=5)
            samples.append((datetime.datetime.now(datetime.timezone.utc),*[float(x.strip()) for x in o.strip().split(',')]))
        except Exception: pass
        time.sleep(0.4)
    import csv
    rows=list(csv.DictReader(open(f'{out}/frames.csv',encoding='utf-8')))
    dts=sorted(float(r['dt_ms']) for r in rows)
    resj=json.load(open(f'{out}/results.json',encoding='utf-8-sig'))
    fs=resj['frameStats']; ms=datetime.datetime.fromisoformat(resj['measure']['startUtc']); me=datetime.datetime.fromisoformat(resj['measure']['endUtc'])
    win=[s for s in samples if ms<=s[0]<=me]
    avg=lambda i: round(statistics.mean([s[i] for s in win]),1) if win else 0
    print(json.dumps(dict(name=name,avgFps=round(fs['avgFps'],2),low1=round(fs['fps1Low'],2),p50=round(statistics.median(dts),2) if dts else 0,p95=round(fs['p95Ms'],2),p99=round(fs['p99Ms'],2),meanMs=round(fs['frameTimeMeanMs'],2),maxMs=round(fs['frameTimeMaxMs'],2),gpu=avg(1),mem=avg(2),power=avg(3),smMHz=avg(4),temp=avg(5),n=len(win))),flush=True)
if __name__=='__main__':
    run(sys.argv[1],sys.argv[2],sys.argv[3],int(sys.argv[4]))
