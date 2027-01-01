import json, os, shutil, subprocess, sys, time, statistics as st, datetime
name=sys.argv[1]; cap=sys.argv[2] if len(sys.argv)>2 else None
warm=int(os.environ.get('WARM','8')); meas=int(os.environ.get('MEAS','25'))
base='build/perf-helix3d'; exe=f'{base}/harness/bin/x64/Release/net10.0-windows/win-x64/Helix3DBench.exe'
out=f'{base}/runs/{name}'; shutil.rmtree(out,ignore_errors=True); os.makedirs(out)
env=dict(os.environ, HELIX3D_WARMUP_SEC=str(warm), HELIX3D_MEASURE_SEC=str(meas))
if cap is not None: env['HELIX3D_MAX_FPS']=cap
p=subprocess.Popen([exe,out,f'{base}/config'],stdout=open(f'{out}/console.txt','w',encoding='utf-8'),stderr=open(f'{out}/err.txt','w',encoding='utf-8'),env=env)
samples=[]
while p.poll() is None:
    try:
        o=subprocess.check_output(['nvidia-smi','--query-gpu=utilization.gpu,memory.used,power.draw,clocks.sm,temperature.gpu','--format=csv,noheader,nounits'],text=True,timeout=5)
        q=subprocess.check_output(['powershell','-NoProfile','-Command','(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average'],text=True,timeout=5)
        samples.append((datetime.datetime.now(datetime.timezone.utc),*[float(x.strip()) for x in o.strip().split(',')],float(q.strip())))
    except Exception as e: pass
    time.sleep(0.4)
res=json.load(open(f'{out}/results.json',encoding='utf-8-sig'))
ms=datetime.datetime.fromisoformat(res['measure']['startUtc']); me=datetime.datetime.fromisoformat(res['measure']['endUtc'])
win=[s for s in samples if ms<=s[0]<=me]
def avg(i): return round(st.mean([s[i] for s in win]),1) if win else 0
fs=res['frameStats']
row=dict(name=name, avgFps=round(fs['avgFps'],2), low1=round(fs['fps1Low'],2), p95=round(fs['p95Ms'],2), p99=round(fs['p99Ms'],2), meanMs=round(fs['frameTimeMeanMs'],2), maxMs=round(fs['frameTimeMaxMs'],2), gpuAvg=avg(1), gpuPeak=round(max([s[1] for s in win]),1) if win else 0, vramAvg=avg(2), vramPeak=round(max([s[2] for s in win]),1) if win else 0, power=avg(3), smMHz=avg(4), temp=avg(5), cpu=avg(6), nGpu=len(win), requiresCopy=res.get('requiresCopy'))
print(json.dumps(row,ensure_ascii=False))
json.dump(row,open(f'{out}/summary.json','w'))
