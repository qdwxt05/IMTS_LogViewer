"""Write read-only comparison expectations from the shipped Python implementation."""
import sys
from pathlib import Path
root = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root))
from log_csv_tool import viewer_model as model

def check(path):
    catalog = model.catalog(path)
    name = path.name if path.is_file() else None
    scope = model.Scope('snap' if name and name.startswith('log_') else 'rec', name)
    # Read PDO00 directly from the checked fixed-layout row, independent of C#.
    import struct
    plans = model.source_plans(catalog, scope)
    values = 0
    end = None
    current = None
    for p in plans:
        if current != p.scan:
            raw = model.d.read_verified(p.scan)
            current = p.scan
        for i in range(p.segment.first, p.segment.last + 1):
            values += struct.unpack_from('<i', raw, (i-1)*1176+20)[0]
        seg = p.segment
        t = (p.origin_dt*1000+(seg.seq_last-p.origin)*catalog.period_ms if catalog.period_ms else p.id)
        if end is None or t > end[0]:
            end = (t, f'{p.scan.path.name}:{seg.last}:{seg.seq_last}')
    valid=[p for p in catalog.plans if p.segment.status=='data']
    return (path, catalog.period_ms or '-', sum(p.segment.last-p.segment.first+1 for p in valid),len(valid),sum(p.segment.last-p.segment.first+1 for p in plans),values,sum(i.code=='NON_BINARY_IO_VALUE' for i in catalog.issues),end[1])

if __name__ == '__main__':
    dirs = sorted(p for p in (root/'Logs').iterdir() if p.is_dir())
    old = root/'logs_old'
    samples = dirs+[old/'jryr_11250319', old/'rkdgh_11260034',old/'rypd2_11260120'/'log_4.txt']
    with Path(sys.argv[1]).open('w',encoding='utf-8') as output:
        for path in samples:
            if path.exists():
                data = check(path)
                print(*data,sep='\t',file=output,flush=True)
