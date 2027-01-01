"""Derive the report metrics from the saved Helix3D performance runs.

Usage: python analyze.py [evidence_root]
Writes metrics.json into the evidence root. Pure read-only analysis of the
results.json / frames.csv / gpu.csv / threads.csv (or proc.csv) files.
"""
import csv
import datetime as dt
import json
import os
import statistics as st
import sys


def parse_utc(text):
    return dt.datetime.fromisoformat(text.replace('Z', '+00:00'))


def percentile(values, p):
    ordered = sorted(values)
    if not ordered:
        return None
    # Same nearest-rank percentile as the harness: index ceil(p * n) - 1
    index = max(0, min(len(ordered) - 1, int(-(-p * len(ordered) // 1)) - 1))
    return ordered[index]


def column_stats(rows, key, window=None, last_n=30):
    values = []
    for row in rows:
        value = row.get(key)
        if value in (None, ''):
            continue
        try:
            values.append(float(value))
        except ValueError:
            continue
    if not values:
        return None
    n = len(values)
    return {
        'samples': n,
        'mean': round(st.mean(values), 3),
        'median': round(st.median(values), 3),
        'min': round(min(values), 3),
        'max': round(max(values), 3),
        'p95': round(percentile(values, 0.95), 3),
        'last30Mean': round(st.mean(values[-last_n:]), 3),
    }


def frames_analysis(path):
    with open(path, newline='', encoding='utf-8-sig') as handle:
        rows = list(csv.DictReader(handle))
    dt_ms = [float(r['dt_ms']) for r in rows if r.get('dt_ms') not in (None, '')]
    if not dt_ms:
        return None
    ordered = sorted(dt_ms)
    result = {
        'samples': len(dt_ms),
        'mean': round(st.mean(dt_ms), 3),
        'median': round(st.median(dt_ms), 3),
        'p95': round(percentile(dt_ms, 0.95), 3),
        'p99': round(percentile(dt_ms, 0.99), 3),
        'max': round(max(dt_ms), 3),
        'stdev': round(st.pstdev(dt_ms), 3),
        'cvPercent': round(100 * st.pstdev(dt_ms) / st.mean(dt_ms), 2),
        'over20ms': sum(1 for v in dt_ms if v > 20),
        'over25ms': sum(1 for v in dt_ms if v > 25),
        'over30ms': sum(1 for v in dt_ms if v > 30),
        'over33ms': sum(1 for v in dt_ms if v > 33.34),
        'over40ms': sum(1 for v in dt_ms if v > 40),
        'over50ms': sum(1 for v in dt_ms if v > 50),
    }
    # spacing between >33ms spikes
    spike_times = [float(r['t_ms']) for r in rows if r.get('dt_ms') and float(r['dt_ms']) > 33.34]
    if len(spike_times) >= 2:
        gaps = [round(b - a, 0) for a, b in zip(spike_times, spike_times[1:])]
        counts = {}
        for g in gaps:
            counts[g] = counts.get(g, 0) + 1
        result['spikeGapMode'] = sorted(counts.items(), key=lambda kv: -kv[1])[:8]
    # per-second FPS from frame timestamps
    seconds = {}
    for r in rows:
        try:
            t = float(r['t_ms'])
            d = float(r['dt_ms'])
        except (KeyError, ValueError):
            continue
        if d <= 0:
            continue
        bucket = int(t // 1000)
        seconds.setdefault(bucket, []).append(d)
    per_sec = [len(v) * 1000.0 / sum(v) for v in seconds.values() if sum(v) > 0]
    if per_sec:
        result['perSecondAvgFpsMin'] = round(min(per_sec), 2)
        result['perSecondAvgFpsMax'] = round(max(per_sec), 2)
    # GC counts if present
    for key in ('gc0', 'gc1', 'gc2'):
        if rows and key in rows[0]:
            first = int(rows[0][key])
            last = int(rows[-1][key])
            result[key + 'Delta'] = last - first
    # engine submit time if present
    if rows and 'submit_ms' in rows[0]:
        submit = [float(r['submit_ms']) for r in rows if r.get('submit_ms')]
        prev_end = [float(r['prev_comp_end_ms']) for r in rows if r.get('prev_comp_end_ms')]
        if submit:
            result['submitMs'] = column_stats(rows, 'submit_ms', last_n=len(rows))
        if prev_end:
            result['prevCompEndMs'] = column_stats(rows, 'prev_comp_end_ms', last_n=len(rows))
    return result


def main():
    root = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    runs = {}
    for name in ('baseline', 'optimized', 'optimized-repeat'):
        run_dir = os.path.join(root, name)
        results_path = os.path.join(run_dir, 'results.json')
        if not os.path.exists(results_path):
            continue
        with open(results_path, encoding='utf-8-sig') as handle:
            results = json.load(handle)
        start = parse_utc(results['measure']['startUtc'])
        end = parse_utc(results['measure']['endUtc'])
        entry = {
            'measure': results['measure'],
            'warmup': results.get('warmup'),
            'frameStats': results['frameStats'],
            'drawCalls': results.get('drawCalls'),
            'requiresCopy': results.get('requiresCopy'),
            'renderTargetPx': results.get('renderTargetPx'),
            'maxFpsSetting': results.get('maxFpsSetting'),
        }
        gpu_path = os.path.join(run_dir, 'gpu.csv')
        if os.path.exists(gpu_path):
            with open(gpu_path, newline='', encoding='utf-8-sig') as handle:
                gpu_rows = list(csv.DictReader(handle))
            time_key = 'utc' if gpu_rows and 'utc' in gpu_rows[0] else ('utc' if 'utc' in (gpu_rows[0] if gpu_rows else {}) else list(gpu_rows[0].keys())[0])
            window = []
            for row in gpu_rows:
                try:
                    stamp = parse_utc(row[time_key])
                except (KeyError, ValueError):
                    continue
                if start <= stamp <= end:
                    window.append(row)
            entry['gpu'] = {
                'windowSamples': len(window),
                'windowStartUtc': window[0][time_key] if window else None,
                'windowEndUtc': window[-1][time_key] if window else None,
                'gpuUtilPct': column_stats(window, 'gpu_util_pct'),
                'vramUsedMiB': column_stats(window, 'mem_used_mib'),
                'powerW': column_stats(window, 'power_w'),
                'tempC': column_stats(window, 'temp_c'),
                'smClockMHz': column_stats(window, 'sm_clock_mhz'),
                'memClockMHz': column_stats(window, 'mem_clock_mhz'),
                'systemCpuPct': column_stats(window, 'cpu_pct'),
            }
        frames_path = os.path.join(run_dir, 'frames.csv')
        if os.path.exists(frames_path):
            entry['frames'] = frames_analysis(frames_path)
        threads_path = os.path.join(run_dir, 'threads.csv')
        if not os.path.exists(threads_path):
            threads_path = os.path.join(run_dir, 'proc.csv')
        if os.path.exists(threads_path):
            with open(threads_path, newline='', encoding='utf-8-sig') as handle:
                thread_rows = list(csv.DictReader(handle))
            if thread_rows:
                first_key = list(thread_rows[0].keys())[0]
                window = []
                for row in thread_rows:
                    try:
                        stamp = parse_utc(row[first_key])
                    except (KeyError, ValueError):
                        continue
                    if start <= stamp <= end:
                        window.append(row)
                entry['threads'] = {'windowSamples': len(window)}
                aliases = {
                    'procCpuMsPerSec': ('proc_cpu_ms_per_s',),
                    'processCpuPct': ('cpu_pct',),
                    'threads': ('threads',),
                    'topThreadCpuMsPerSec': ('top_thread_cpu_ms_per_s',),
                    'workPoints': ('work_points',),
                    'workingSetMiB': ('ws_mb', 'working_set_mb'),
                    'privateMiB': ('private_mb',),
                }
                headers = list(thread_rows[0].keys())
                for label, candidates in aliases.items():
                    for candidate in candidates:
                        if candidate in headers:
                            entry['threads'][label] = column_stats(window, candidate)
                            break
        runs[name] = entry
    output = {'generatedBy': 'analyze.py', 'runs': runs}
    with open(os.path.join(root, 'metrics.json'), 'w', encoding='utf-8') as handle:
        json.dump(output, handle, ensure_ascii=False, indent=2)
    print(json.dumps(output, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
